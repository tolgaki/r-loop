# retrieval-loop

An intelligent document retrieval CLI that combines the [Microsoft 365 Copilot Retrieval API](https://learn.microsoft.com/en-us/microsoft-365/copilot/extensibility/api/ai-services/retrieval/overview) with an OpenAI LLM to find, evaluate, and filter relevant documents from your Microsoft 365 tenant.

Instead of requiring you to craft precise search queries, `retrieval-loop` takes a natural language question and uses an LLM-driven agentic loop to decompose it into targeted searches, evaluate results for relevance, and iteratively refine until the best documents are found.

## How It Works

```
┌──────────────┐     ┌──────────────┐     ┌─────────────────────┐
│  User Query  │────>│   OpenAI     │────>│  Copilot Retrieval  │
│  -q "..."    │     │   LLM Loop   │<────│  API (Graph)        │
└──────────────┘     │              │     └─────────────────────┘
                     │  Evaluate    │
                     │  Refine      │
                     │  Re-query    │
                     └──────┬───────┘
                            │
                     ┌──────▼───────┐
                     │ Filtered JSON│
                     │   (stdout)   │
                     └──────────────┘
```

1. You provide a natural language query
2. The LLM decomposes it into one or more targeted search queries
3. Each query is executed against the Copilot Retrieval API
4. The LLM evaluates returned results for relevance
5. If gaps exist, the LLM issues follow-up queries with refined keywords or filters
6. Once satisfied, the LLM selects the most relevant results
7. Selected results are output as JSON to stdout

Progress and reasoning are written to stderr so they don't interfere with JSON output.

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (preview)
- A Microsoft 365 tenant with [Copilot licenses](https://learn.microsoft.com/en-us/microsoft-365/copilot/extensibility/api/ai-services/retrieval/overview#licensing)
- An [Azure AD app registration](#azure-ad-app-registration)
- An [OpenAI API key](https://platform.openai.com/api-keys)

## Quick Start

```bash
# Clone and build
git clone https://github.com/YOUR_ORG/retrieval-loop.git
cd retrieval-loop
dotnet build

# Configure
export AZURE_CLIENT_ID="your-app-registration-client-id"
export AZURE_TENANT_ID="your-tenant-id"        # optional, defaults to "organizations"
export OPENAI_API_KEY="sk-..."

# Run
./bin/Debug/net10.0/retrieval-loop -q "quarterly budget report"
```

On first run, a browser window will open for Microsoft sign-in. Subsequent runs use cached tokens.

## Usage

```
retrieval-loop [options]

Options:
  -q, --query <query> (REQUIRED)     Natural language query to search for
  --data-source <data-source>        Data source [default: sharePoint]
  --max-iterations <max-iterations>  Maximum LLM retrieval loop iterations [default: 5]
  -?, -h, --help                     Show help and usage information
```

### Examples

```bash
# Search SharePoint (default)
retrieval-loop -q "onboarding checklist for new engineers"

# Search OneDrive for Business
retrieval-loop -q "my expense reports from March" --data-source oneDriveBusiness

# Search Copilot connectors (e.g. ServiceNow, Salesforce)
retrieval-loop -q "VPN setup instructions" --data-source externalItem

# Limit the LLM to 3 search iterations
retrieval-loop -q "security compliance policies" --max-iterations 3

# Pipe JSON output to jq
retrieval-loop -q "project roadmap 2026" 2>/dev/null | jq '.[].webUrl'
```

### Data Sources

| Value | Source | Required Permissions |
|-------|--------|---------------------|
| `sharePoint` | SharePoint Online sites and document libraries | `Files.Read.All` + `Sites.Read.All` |
| `oneDriveBusiness` | OneDrive for Business | `Files.Read.All` + `Sites.Read.All` |
| `externalItem` | Copilot connectors (ServiceNow, Salesforce, etc.) | `ExternalItem.Read.All` |

## Output Format

Stdout contains a JSON array of retrieval hits matching the [Copilot Retrieval API response schema](https://learn.microsoft.com/en-us/microsoft-365/copilot/extensibility/api/ai-services/retrieval/copilotroot-retrieval):

```json
[
  {
    "webUrl": "https://contoso.sharepoint.com/sites/Finance/Q1Budget.docx",
    "extracts": [
      {
        "text": "The Q1 2026 budget allocates $2.4M to engineering infrastructure...",
        "relevanceScore": 0.87
      }
    ],
    "resourceType": "listItem",
    "resourceMetadata": {
      "title": "Q1 2026 Budget",
      "author": "Jane Smith"
    },
    "sensitivityLabel": {
      "sensitivityLabelId": "f71f1f74-...",
      "displayName": "Confidential"
    }
  }
]
```

Stderr shows the LLM's search process in real time:

```
Query: "quarterly budget report"
Data source: sharePoint

[Iteration 1] Searching: "quarterly budget report"
  Found 8 results (total: 8)
[Iteration 1] Searching: "Q1 Q2 Q3 Q4 budget financial report"
  Found 6 results (total: 14)
[Finish] Selected results cover quarterly budget documents from Finance and
         Operations teams. The initial broad search found the core documents,
         and the follow-up with quarter-specific terms found additional reports.
[Finish] Selected 5 of 14 results
```

## Architecture

### Project Structure

```
retrieval-loop/
├── RetrievalLoop.csproj              # Project file (net10.0)
├── Program.cs                        # CLI entry point
├── Auth/
│   └── MsalAuthService.cs           # MSAL authentication
├── Graph/
│   ├── RetrievalApiClient.cs        # Retrieval API HTTP client
│   └── RetrievalModels.cs           # Request/response DTOs
└── Orchestration/
    └── QueryOrchestrator.cs         # LLM agentic retrieval loop
```

### The Orchestrator in Detail

The `QueryOrchestrator` (`Orchestration/QueryOrchestrator.cs`) is the core of retrieval-loop. It implements an **agentic tool-calling loop** where an OpenAI LLM autonomously drives the retrieval process.

#### Model

The orchestrator uses **`gpt-4.1-mini`** -- a fast, cost-effective model with strong tool-calling capabilities. It handles query decomposition, result evaluation, and iterative refinement reliably.

#### Tools

The LLM has access to two tools:

**`search`** -- Executes a query against the Copilot Retrieval API.

| Parameter | Type | Required | Description |
|-----------|------|----------|-------------|
| `query` | string | Yes | Natural language search query |
| `filter` | string | No | KQL filter expression (e.g. `FileExtension:"docx"`, `Author:"John"`) |
| `max_results` | integer | No | Max results 1-25, default 10 |

**`finish`** -- Ends the loop and returns selected results.

| Parameter | Type | Required | Description |
|-----------|------|----------|-------------|
| `selected_indices` | int[] | Yes | 0-based indices from the accumulated results list |
| `reasoning` | string | Yes | Explanation of selection and search completeness |

#### Loop Mechanics

```
                    ┌─────────────────────────────────┐
                    │         System Prompt            │
                    │  + User Query                    │
                    └────────────┬────────────────────-┘
                                 │
                    ┌────────────▼─────────────────────┐
              ┌────>│      LLM Completion              │
              │     │  (with search + finish tools)    │
              │     └────────────┬─────────────────────┘
              │                  │
              │     ┌────────────▼─────────────────────┐
              │     │     FinishReason?                 │
              │     └──┬──────────┬────────────────────┘
              │        │          │
              │   ToolCalls      Stop
              │        │          │
              │  ┌─────▼────┐    └──> Return accumulated results
              │  │ search?  │──Yes──> Call Retrieval API
              │  │          │         Add hits to accumulated list
              │  │          │         Format summary for LLM
              │  │          │         Add ToolMessage to conversation
              │  └─────┬────┘         │
              │        │              │
              │  ┌─────▼────┐        │
              │  │ finish?  │──Yes──> Filter by selected_indices
              │  │          │         Serialize as JSON
              │  │          │         Return (exit loop)
              │  └──────────┘
              │        │
              └────────┘  (next iteration)
```

1. **Initialization**: The conversation starts with a system prompt instructing the LLM on its retrieval strategy, plus the user's query.

2. **Iteration**: Each loop iteration sends the full conversation to the LLM. The LLM responds with either tool calls or a text completion.

3. **Tool dispatch**: When the LLM calls `search`, the orchestrator:
   - Extracts query, filter, and max_results from the function arguments
   - Calls the Retrieval API via `RetrievalApiClient`
   - Assigns each result a global index (accumulated across all searches)
   - Formats a concise summary for the LLM (title, URL, type, truncated extracts with relevance scores)
   - Adds the summary as a `ToolMessage` in the conversation

4. **Parallel tool calls**: The LLM can invoke multiple `search` calls in a single turn. These searches are executed in parallel, and all tool responses are added to the conversation before the next LLM turn.

5. **Finish**: When the LLM calls `finish`, it provides the indices of results it deems relevant plus its reasoning. The orchestrator filters the accumulated results and returns them as JSON.

6. **Safety**: Tool use is required for the retrieval loop. If the model responds with plain text instead of using tools, the orchestrator re-prompts it to continue with `search` and `finish`. A configurable `--max-iterations` (default 5) prevents runaway loops; if the limit is reached, the orchestrator forces a final `finish` over the accumulated candidates instead of returning every hit.

#### System Prompt Strategy

The system prompt instructs the LLM to:

- **Start broad**: Begin with the most direct interpretation of the user's query
- **Evaluate critically**: Assess whether returned results are actually relevant
- **Refine iteratively**: Try synonyms, related terms, and KQL filters for follow-up searches
- **Avoid repetition**: Never repeat the exact same search query
- **Prefer quality**: Only select truly relevant results in the finish call

#### Context Management

To keep the LLM conversation manageable:
- Extracts are truncated to 200 characters in the LLM summary
- At most 2 extracts per result are shown to the LLM
- Full result data is preserved in the accumulated list and returned unmodified in the final output
- The default `max_results` per search is 10 (not the API maximum of 25)

### Authentication

`MsalAuthService` (`Auth/MsalAuthService.cs`) handles Microsoft Entra ID authentication:

1. **Broker first**: Attempts brokered auth (Windows WAM / macOS Enterprise SSO plug-in) for seamless SSO
2. **Broker fallback**: If the broker is unavailable (no Company Portal, no SSO extension), automatically falls back to browser-based interactive auth
3. **Silent renewal**: On subsequent runs, tokens are acquired silently from the persistent cache
4. **Tenant-aware account selection**: When `AZURE_TENANT_ID` is set to a specific tenant, cached accounts are filtered to that tenant to avoid cross-tenant sign-in surprises
5. **Token cache**: Stored securely per-platform -- macOS Keychain, Windows DPAPI, Linux Keyring

### Retrieval API Client

`RetrievalApiClient` (`Graph/RetrievalApiClient.cs`) wraps the Microsoft Graph Copilot Retrieval API:

- **Endpoint**: `POST https://graph.microsoft.com/v1.0/copilot/retrieval`
- **Automatic retry**: Retries once on HTTP 401 (re-acquires token) and HTTP 429 (respects `Retry-After` header)
- **Query length**: Automatically truncates queries to the 1500-character API limit
- **Result cap**: Clamps `maximumNumberOfResults` to the API limit of 25
- **Metadata**: Always requests `title` and `author` resource metadata

## Azure AD App Registration

1. Go to the [Azure Portal](https://portal.azure.com/) > **Microsoft Entra ID** > **App registrations** > **New registration**

2. Configure:
   - **Name**: `retrieval-loop` (or any name)
   - **Supported account types**: Accounts in this organizational directory only (single tenant)
   - **Redirect URI**: Leave blank for now

3. After creation, go to **Authentication**:
   - Click **Add a platform** > **Mobile and desktop applications**
   - Add `http://localhost` as a redirect URI
   - Optionally add `msalYOUR_CLIENT_ID://auth` (replace with your actual client ID)
   - Set **Allow public client flows** to **Yes**
   - Save

4. Go to **API permissions**:
   - Click **Add a permission** > **Microsoft Graph** > **Delegated permissions**
   - Add: `Files.Read.All`, `Sites.Read.All`
   - If using Copilot connectors (`externalItem`), also add: `ExternalItem.Read.All`
   - Click **Grant admin consent** (requires admin)

5. Copy the **Application (client) ID** from the Overview page -- this is your `AZURE_CLIENT_ID`.

## Environment Variables

| Variable | Required | Description |
|----------|----------|-------------|
| `AZURE_CLIENT_ID` | Yes | Application (client) ID from app registration |
| `AZURE_TENANT_ID` | No | Directory (tenant) ID. Defaults to `"organizations"` (any work/school account). Set this on shared dev machines to constrain cached-account selection to the intended tenant. |
| `OPENAI_API_KEY` | Yes | OpenAI API key with access to `gpt-4.1-mini` |

## API Rate Limits

The Copilot Retrieval API enforces **200 requests per user per hour**. With the default max of 5 iterations and the LLM typically issuing 1-3 searches per iteration, a single run uses approximately 2-10 API calls. The client automatically handles HTTP 429 responses by respecting the `Retry-After` header.

## Licensing

The Copilot Retrieval API requires one of:
- A **Microsoft 365 Copilot** license for the calling user
- **Pay-as-you-go** consumption (preview) for tenant-level sources (SharePoint, Copilot connectors)

See [Microsoft's licensing documentation](https://learn.microsoft.com/en-us/microsoft-365/copilot/extensibility/api/ai-services/retrieval/overview#licensing) for details.

## Building

```bash
dotnet build
```

For a self-contained publish:

```bash
dotnet publish -c Release -r osx-arm64 --self-contained
dotnet publish -c Release -r win-x64 --self-contained
dotnet publish -c Release -r linux-x64 --self-contained
```

## License

This project is licensed under the Apache License 2.0 -- see the [LICENSE](LICENSE) file for details.
