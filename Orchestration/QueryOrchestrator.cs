using System.ClientModel;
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
        - If a search returns no results, try alternative phrasings, broader terms, or remove filters
        - Avoid selecting near-duplicate documents (same content at different URLs or versions)
        - When multiple results cover similar content, prefer the one with the higher relevance score
        - If results include sensitivity labels, note them but do not exclude solely based on label
        - Duplicate results across searches are automatically removed; only unique results are shown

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
        _chatClient = new ChatClient(Model, new ApiKeyCredential(openAiApiKey));
        _maxIterations = maxIterations;
    }

    public async Task<string> RunAsync(string userQuery, string dataSource, CancellationToken ct = default)
    {
        var messages = new List<ChatMessage>
        {
            new SystemChatMessage(SystemPrompt),
            new UserChatMessage($"Find documents related to: {userQuery}")
        };

        var options = CreateRetrievalOptions();

        var accumulatedResults = new List<RetrievalHit>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasExecutedSearch = false;

        for (int iteration = 0; iteration < _maxIterations; iteration++)
        {
            ChatCompletion completion = await _chatClient.CompleteChatAsync(messages, options, ct);

            if (completion.FinishReason == ChatFinishReason.ToolCalls)
            {
                messages.Add(new AssistantChatMessage(completion));

                // Separate search and finish calls for parallel execution
                var searchCalls = completion.ToolCalls.Where(tc => tc.FunctionName == "search").ToList();
                var finishCall = completion.ToolCalls.FirstOrDefault(tc => tc.FunctionName == "finish");
                var otherCalls = completion.ToolCalls.Where(tc => tc.FunctionName is not "search" and not "finish").ToList();

                // Execute all searches in parallel
                if (searchCalls.Count > 0)
                {
                    hasExecutedSearch = true;
                    var searchTasks = searchCalls.Select(tc =>
                        ExecuteSearchAsync(tc, dataSource, iteration, ct)).ToArray();
                    var searchResults = await Task.WhenAll(searchTasks);

                    for (int i = 0; i < searchCalls.Count; i++)
                    {
                        var toolMessage = MergeSearchResult(
                            searchResults[i], accumulatedResults, seenKeys);
                        messages.Add(new ToolChatMessage(searchCalls[i].Id, toolMessage));
                    }
                }

                // Handle unknown tools
                foreach (var tc in otherCalls)
                {
                    messages.Add(new ToolChatMessage(tc.Id, $"Unknown tool: {tc.FunctionName}"));
                }

                // Handle finish last
                if (finishCall is not null)
                {
                    var result = HandleFinish(finishCall, accumulatedResults);
                    if (result.IsFinished)
                        return result.Output!;
                    messages.Add(new ToolChatMessage(finishCall.Id, result.Output!));
                }
            }
            else if (completion.FinishReason == ChatFinishReason.Stop)
            {
                messages.Add(new AssistantChatMessage(completion));

                var text = completion.Content.FirstOrDefault()?.Text;
                if (text is not null)
                    Console.Error.WriteLine($"[LLM] {text}");

                if (!hasExecutedSearch)
                {
                    Console.Error.WriteLine("[Warning] Model responded without using retrieval tools. Retrying with explicit guidance.");
                    messages.Add(new UserChatMessage(
                        "Use the available tools to complete the task. Start with search, then call finish when you have selected the best results."));
                    continue;
                }

                Console.Error.WriteLine("[Warning] Model responded without calling finish. Forcing a final selection.");
                return await ForceFinishAsync(messages, accumulatedResults, ct);
            }
            else
            {
                Console.Error.WriteLine($"[Warning] Unexpected finish reason: {completion.FinishReason}");
                break;
            }
        }

        if (!hasExecutedSearch)
            throw new InvalidOperationException("The model did not call the retrieval tools.");

        Console.Error.WriteLine($"[Warning] Max iterations ({_maxIterations}) reached. Forcing a final selection.");
        return await ForceFinishAsync(messages, accumulatedResults, ct);
    }

    private string MergeSearchResult(
        SearchResult result,
        List<RetrievalHit> accumulatedResults,
        HashSet<string> seenKeys)
    {
        if (!result.IsSuccess)
            return result.Error!;

        var hits = result.Hits!;
        var uniqueHits = hits
            .Where(h => seenKeys.Add(GetDeduplicationKey(h)))
            .ToList();
        var dupeCount = hits.Count - uniqueHits.Count;

        int startIdx = accumulatedResults.Count;
        accumulatedResults.AddRange(uniqueHits);

        var summary = FormatResultsForLlm(uniqueHits, startIdx);
        if (dupeCount > 0)
            summary += $"({dupeCount} duplicate result(s) omitted)\n";

        Console.Error.WriteLine($"  Found {hits.Count} results ({dupeCount} duplicates removed, total: {accumulatedResults.Count})");
        return summary;
    }

    private async Task<SearchResult> ExecuteSearchAsync(
        ChatToolCall toolCall,
        string dataSource,
        int iteration,
        CancellationToken ct)
    {
        try
        {
            using var args = JsonDocument.Parse(toolCall.FunctionArguments);
            var root = args.RootElement;

            var query = root.GetProperty("query").GetString()!;
            var filter = root.TryGetProperty("filter", out var f) ? f.GetString() : null;
            var maxResults = root.TryGetProperty("max_results", out var m) ? m.GetInt32() : 10;

            Console.Error.WriteLine($"[Iteration {iteration + 1}] Searching: \"{query}\"{(filter is not null ? $" (filter: {filter})" : "")}");

            var response = await _retrievalClient.SearchAsync(query, dataSource, maxResults, filter, ct);
            return new SearchResult { Hits = response.RetrievalHits };
        }
        catch (JsonException ex)
        {
            Console.Error.WriteLine($"[Warning] Failed to parse search arguments: {ex.Message}");
            return new SearchResult { Error = $"Error parsing arguments: {ex.Message}. Please try again with valid JSON." };
        }
        catch (HttpRequestException ex)
        {
            Console.Error.WriteLine($"[Warning] Search failed: {ex.Message}");
            return new SearchResult { Error = $"Search failed: {ex.Message}. Try a different query." };
        }
    }

    private ToolCallResult HandleFinish(
        ChatToolCall toolCall,
        List<RetrievalHit> accumulatedResults)
    {
        try
        {
            using var args = JsonDocument.Parse(toolCall.FunctionArguments);
            var root = args.RootElement;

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
        catch (JsonException ex)
        {
            Console.Error.WriteLine($"[Warning] Failed to parse finish arguments: {ex.Message}");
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

            var author = hit.ResourceMetadata?.GetValueOrDefault("author");
            if (author is not null)
                sb.AppendLine($"  Author: {author}");

            if (hit.SensitivityLabel?.DisplayName is not null)
                sb.AppendLine($"  Sensitivity: {hit.SensitivityLabel.DisplayName}");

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

    private static string GetDeduplicationKey(RetrievalHit hit)
    {
        if (hit.WebUrl is not null)
            return hit.WebUrl;
        var title = hit.ResourceMetadata?.GetValueOrDefault("title") ?? "";
        var extract = hit.Extracts.FirstOrDefault()?.Text ?? "";
        return $"\0{title}\0{extract}";
    }

    private static string SerializeResults(List<RetrievalHit> results)
    {
        return JsonSerializer.Serialize(results, RetrievalJsonContext.Default.ListRetrievalHit);
    }

    private static ChatCompletionOptions CreateRetrievalOptions()
    {
        return new ChatCompletionOptions
        {
            Tools = { SearchTool, FinishTool },
            ToolChoice = ChatToolChoice.CreateRequiredChoice(),
            AllowParallelToolCalls = true
        };
    }

    private async Task<string> ForceFinishAsync(
        List<ChatMessage> messages,
        List<RetrievalHit> accumulatedResults,
        CancellationToken ct)
    {
        if (accumulatedResults.Count == 0)
        {
            Console.Error.WriteLine("[Finish] No results accumulated; returning an empty selection.");
            return SerializeResults(accumulatedResults);
        }

        var finishMessages = new List<ChatMessage>(messages)
        {
            new UserChatMessage(
                "Call finish now using only the accumulated results already returned. Do not call search again.")
        };

        var finishOptions = new ChatCompletionOptions
        {
            Tools = { FinishTool },
            ToolChoice = ChatToolChoice.CreateFunctionChoice("finish"),
            AllowParallelToolCalls = false
        };

        ChatCompletion completion = await _chatClient.CompleteChatAsync(finishMessages, finishOptions, ct);
        if (completion.FinishReason == ChatFinishReason.ToolCalls)
        {
            var finishCall = completion.ToolCalls.FirstOrDefault(tc => tc.FunctionName == "finish");
            if (finishCall is not null)
            {
                var result = HandleFinish(finishCall, accumulatedResults);
                if (result.IsFinished)
                    return result.Output!;
            }
        }

        Console.Error.WriteLine("[Warning] Forced finish did not produce a valid selection. Falling back to top-ranked results.");
        return SerializeResults(SelectTopResults(accumulatedResults));
    }

    private static List<RetrievalHit> SelectTopResults(List<RetrievalHit> accumulatedResults, int maxResults = 5)
    {
        return accumulatedResults
            .OrderByDescending(hit => hit.Extracts
                .Select(extract => extract.RelevanceScore ?? double.NegativeInfinity)
                .DefaultIfEmpty(double.NegativeInfinity)
                .Max())
            .ThenBy(hit => hit.ResourceMetadata?.GetValueOrDefault("title") ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Min(maxResults, accumulatedResults.Count))
            .ToList();
    }

    private struct ToolCallResult
    {
        public string? Output;
        public bool IsFinished;
    }

    private readonly struct SearchResult
    {
        public List<RetrievalHit>? Hits { get; init; }
        public string? Error { get; init; }
        public bool IsSuccess => Hits is not null;
    }
}
