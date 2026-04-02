using System.CommandLine;
using System.CommandLine.Parsing;
using RetrievalLoop.Auth;
using RetrievalLoop.Graph;
using RetrievalLoop.Orchestration;

var queryOption = new Option<string>("-q", "--query")
{
    Description = "Natural language query to search for",
    Required = true
};

var dataSourceOption = new Option<string>("--data-source")
{
    Description = "Data source: sharePoint, oneDriveBusiness, or externalItem",
    DefaultValueFactory = _ => "sharePoint"
};
dataSourceOption.Validators.Add(result =>
{
    var val = result.GetValue(dataSourceOption);
    if (val is not ("sharePoint" or "oneDriveBusiness" or "externalItem"))
        result.AddError("Must be one of: sharePoint, oneDriveBusiness, externalItem");
});

var maxIterationsOption = new Option<int>("--max-iterations")
{
    Description = "Maximum LLM retrieval loop iterations",
    DefaultValueFactory = _ => 5
};
maxIterationsOption.Validators.Add(result =>
{
    var val = result.GetValue(maxIterationsOption);
    if (val is < 1 or > 20)
        result.AddError("Must be between 1 and 20");
});

var rootCommand = new RootCommand("Intelligent document retrieval using Microsoft 365 Copilot Retrieval API and OpenAI")
{
    queryOption,
    dataSourceOption,
    maxIterationsOption
};

rootCommand.SetAction(async parseResult =>
{
    var query = parseResult.GetValue(queryOption)!;
    var dataSource = parseResult.GetValue(dataSourceOption)!;
    var maxIterations = parseResult.GetValue(maxIterationsOption);

    var clientId = Environment.GetEnvironmentVariable("AZURE_CLIENT_ID");
    if (string.IsNullOrEmpty(clientId))
    {
        Console.Error.WriteLine("Error: AZURE_CLIENT_ID environment variable is required.");
        return;
    }

    var openAiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
    if (string.IsNullOrEmpty(openAiKey))
    {
        Console.Error.WriteLine("Error: OPENAI_API_KEY environment variable is required.");
        return;
    }

    var tenantId = Environment.GetEnvironmentVariable("AZURE_TENANT_ID") ?? "organizations";

    try
    {
        var authService = new MsalAuthService(clientId, tenantId);
        var retrievalClient = new RetrievalApiClient(authService);
        var orchestrator = new QueryOrchestrator(retrievalClient, openAiKey, maxIterations);

        Console.Error.WriteLine($"Query: \"{query}\"");
        Console.Error.WriteLine($"Data source: {dataSource}");
        Console.Error.WriteLine();

        var result = await orchestrator.RunAsync(query, dataSource, CancellationToken.None);
        Console.WriteLine(result);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        Console.Error.WriteLine($"Error: {ex.Message}");
    }
});

return await rootCommand.Parse(args).InvokeAsync();
