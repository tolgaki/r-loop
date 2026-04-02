using System.Text;
using System.Text.Json;
using OpenAI;
using OpenAI.Chat;
using RetrievalLoop.Graph;

namespace RetrievalLoop.Orchestration;

public sealed class QueryOrchestrator
{
    private const string Model = "gpt-4.1-mini";

    private static readonly string SystemPrompt = """
        You are a document retrieval assistant. Your job is to find the most relevant documents
        in Microsoft 365 for the user's query using the search tool.

        Strategy:
        1. Decompose the user's query into one or more targeted search queries
        2. Call the search tool for each query — you can call it multiple times in a single turn
        3. Evaluate the returned results: are they relevant? Are there gaps?
        4. If needed, issue follow-up searches with refined keywords, synonyms, or KQL filters
        5. When satisfied, call the finish tool with the indices of the most relevant results

        Guidelines:
        - Start with the most direct interpretation of the query, then broaden if needed
        - Use KQL filters when useful (e.g. FileExtension:"pptx", Author:"Name", Path:"https://...")
        - Do NOT repeat the exact same search query
        - Consider synonyms, abbreviations, and related terms for follow-up queries
        - Prefer quality over quantity — only select truly relevant results in finish
        - You can call multiple search tools in a single response to parallelize queries

        The accumulated results are numbered with global indices. Use those numbers when calling finish.
        """;

    private static readonly ChatTool SearchTool = ChatTool.CreateFunctionTool(
        functionName: "search",
        functionDescription:
            "Search Microsoft 365 for documents using the Copilot Retrieval API. " +
            "Call this multiple times with different queries to explore different angles.",
        functionParameters: BinaryData.FromBytes("""
            {
              "type": "object",
              "properties": {
                "query": {
                  "type": "string",
                  "description": "Natural language search query. Be specific and targeted."
                },
                "filter": {
                  "type": "string",
                  "description": "Optional KQL filter expression, e.g. FileExtension:\"docx\" or Author:\"John\""
                },
                "max_results": {
                  "type": "integer",
                  "description": "Maximum results to return (1-25, default 10)"
                }
              },
              "required": ["query"],
              "additionalProperties": false
            }
            """u8.ToArray()));

    private static readonly ChatTool FinishTool = ChatTool.CreateFunctionTool(
        functionName: "finish",
        functionDescription:
            "Call this when you have gathered enough relevant results. " +
            "Provide the indices of results to include in the final answer.",
        functionParameters: BinaryData.FromBytes("""
            {
              "type": "object",
              "properties": {
                "selected_indices": {
                  "type": "array",
                  "items": { "type": "integer" },
                  "description": "0-based indices of results to keep from the accumulated results list"
                },
                "reasoning": {
                  "type": "string",
                  "description": "Brief explanation of selection and search completeness"
                }
              },
              "required": ["selected_indices", "reasoning"],
              "additionalProperties": false
            }
            """u8.ToArray()));

    private readonly RetrievalApiClient _retrievalClient;
    private readonly ChatClient _chatClient;
    private readonly int _maxIterations;

    public QueryOrchestrator(RetrievalApiClient retrievalClient, string openAiApiKey, int maxIterations = 5)
    {
        _retrievalClient = retrievalClient;
        _chatClient = new ChatClient(Model, openAiApiKey);
        _maxIterations = maxIterations;
    }

    public async Task<string> RunAsync(string userQuery, string dataSource, CancellationToken ct = default)
    {
        var messages = new List<ChatMessage>
        {
            new SystemChatMessage(SystemPrompt),
            new UserChatMessage($"Find documents related to: {userQuery}")
        };

        var options = new ChatCompletionOptions
        {
            Tools = { SearchTool, FinishTool }
        };

        var accumulatedResults = new List<RetrievalHit>();

        for (int iteration = 0; iteration < _maxIterations; iteration++)
        {
            ChatCompletion completion = await _chatClient.CompleteChatAsync(messages, options, ct);

            if (completion.FinishReason == ChatFinishReason.ToolCalls)
            {
                messages.Add(new AssistantChatMessage(completion));

                foreach (var toolCall in completion.ToolCalls)
                {
                    var result = await HandleToolCallAsync(
                        toolCall, dataSource, accumulatedResults, iteration, ct);

                    if (result.IsFinished)
                        return result.Output!;

                    messages.Add(new ToolChatMessage(toolCall.Id, result.Output!));
                }
            }
            else if (completion.FinishReason == ChatFinishReason.Stop)
            {
                // LLM responded with text instead of tool call
                var text = completion.Content.FirstOrDefault()?.Text;
                if (text is not null)
                    Console.Error.WriteLine($"[LLM] {text}");

                return SerializeResults(accumulatedResults);
            }
            else
            {
                Console.Error.WriteLine($"[Warning] Unexpected finish reason: {completion.FinishReason}");
                break;
            }
        }

        Console.Error.WriteLine($"[Warning] Max iterations ({_maxIterations}) reached. Returning all results.");
        return SerializeResults(accumulatedResults);
    }

    private async Task<ToolCallResult> HandleToolCallAsync(
        ChatToolCall toolCall,
        string dataSource,
        List<RetrievalHit> accumulatedResults,
        int iteration,
        CancellationToken ct)
    {
        try
        {
            using var args = JsonDocument.Parse(toolCall.FunctionArguments);
            var root = args.RootElement;

            if (toolCall.FunctionName == "search")
            {
                var query = root.GetProperty("query").GetString()!;
                var filter = root.TryGetProperty("filter", out var f) ? f.GetString() : null;
                var maxResults = root.TryGetProperty("max_results", out var m) ? m.GetInt32() : 10;

                Console.Error.WriteLine($"[Iteration {iteration + 1}] Searching: \"{query}\"{(filter is not null ? $" (filter: {filter})" : "")}");

                var response = await _retrievalClient.SearchAsync(query, dataSource, maxResults, filter, ct);
                int startIdx = accumulatedResults.Count;
                accumulatedResults.AddRange(response.RetrievalHits);

                Console.Error.WriteLine($"  Found {response.RetrievalHits.Count} results (total: {accumulatedResults.Count})");

                var summary = FormatResultsForLlm(response.RetrievalHits, startIdx);
                return new ToolCallResult { Output = summary };
            }

            if (toolCall.FunctionName == "finish")
            {
                var indices = root.GetProperty("selected_indices")
                    .EnumerateArray()
                    .Select(e => e.GetInt32())
                    .Where(i => i >= 0 && i < accumulatedResults.Count)
                    .Distinct()
                    .ToList();

                var reasoning = root.TryGetProperty("reasoning", out var r) ? r.GetString() : null;
                if (reasoning is not null)
                    Console.Error.WriteLine($"[Finish] {reasoning}");

                Console.Error.WriteLine($"[Finish] Selected {indices.Count} of {accumulatedResults.Count} results");

                var selected = indices.Select(i => accumulatedResults[i]).ToList();
                return new ToolCallResult { Output = SerializeResults(selected), IsFinished = true };
            }

            return new ToolCallResult { Output = $"Unknown tool: {toolCall.FunctionName}" };
        }
        catch (JsonException ex)
        {
            Console.Error.WriteLine($"[Warning] Failed to parse tool arguments: {ex.Message}");
            return new ToolCallResult { Output = $"Error parsing arguments: {ex.Message}. Please try again with valid JSON." };
        }
    }

    private static string FormatResultsForLlm(List<RetrievalHit> hits, int startIndex)
    {
        if (hits.Count == 0)
            return "No results found for this query.";

        var sb = new StringBuilder();
        sb.AppendLine($"Found {hits.Count} results:");
        sb.AppendLine();

        for (int i = 0; i < hits.Count; i++)
        {
            var hit = hits[i];
            var title = hit.ResourceMetadata?.GetValueOrDefault("title") ?? "(no title)";
            sb.AppendLine($"[{startIndex + i}] \"{title}\"");
            sb.AppendLine($"  URL: {hit.WebUrl}");
            sb.AppendLine($"  Type: {hit.ResourceType}");

            foreach (var extract in hit.Extracts.Take(2))
            {
                var text = extract.Text?.Length > 200
                    ? extract.Text[..200] + "..."
                    : extract.Text;
                var score = extract.RelevanceScore.HasValue
                    ? $" (score: {extract.RelevanceScore:F2})"
                    : "";
                sb.AppendLine($"  Extract{score}: {text}");
            }
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static string SerializeResults(List<RetrievalHit> results)
    {
        return JsonSerializer.Serialize(results, RetrievalJsonContext.Default.ListRetrievalHit);
    }

    private struct ToolCallResult
    {
        public string? Output;
        public bool IsFinished;
    }
}
