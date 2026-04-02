# Contributing to retrieval-loop

Thank you for your interest in contributing! This document provides guidelines and information for contributors.

## Code of Conduct

By participating in this project, you agree to maintain a respectful and inclusive environment for everyone.

## How to Contribute

### Reporting Issues

- Use [GitHub Issues](../../issues) to report bugs or request features
- Search existing issues before creating a new one
- Include reproduction steps, expected behavior, and actual behavior for bugs
- Include your .NET SDK version (`dotnet --version`) and OS

### Pull Requests

1. **Fork** the repository
2. **Create a branch** from `main` for your change:
   ```bash
   git checkout -b feature/your-feature-name
   ```
3. **Make your changes** -- keep commits focused and atomic
4. **Build and test** locally:
   ```bash
   dotnet build
   ```
5. **Submit a pull request** to `main` with a clear description of the change

### PR Guidelines

- Keep changes focused -- one feature or fix per PR
- Follow existing code style and patterns
- Update documentation if your change affects user-facing behavior
- Add comments only where the logic isn't self-evident

## Development Setup

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (preview)
- An OpenAI API key (for integration testing)
- A Microsoft 365 tenant with Copilot licenses (for end-to-end testing)

### Building

```bash
git clone https://github.com/YOUR_ORG/retrieval-loop.git
cd retrieval-loop
dotnet build
```

### Project Structure

```
├── Program.cs                        # CLI entry point (System.CommandLine)
├── Auth/
│   └── MsalAuthService.cs           # MSAL brokered auth + token cache
├── Graph/
│   ├── RetrievalApiClient.cs        # Copilot Retrieval API HTTP client
│   └── RetrievalModels.cs           # Request/response DTOs
└── Orchestration/
    └── QueryOrchestrator.cs         # LLM agentic retrieval loop
```

### Key Dependencies

| Package | Purpose |
|---------|---------|
| `System.CommandLine` | CLI parsing |
| `Microsoft.Identity.Client` + `.Broker` + `.Extensions.Msal` | MSAL authentication |
| `OpenAI` | OpenAI API client |

## Areas for Contribution

- **Multi-data-source support**: Allow querying multiple data sources (sharePoint + oneDriveBusiness) in a single run
- **Configurable LLM**: Support Azure OpenAI endpoints and other models
- **Output formats**: Support for table, CSV, or other output formats beyond JSON
- **Filter presets**: Named filter presets for common query patterns
- **Streaming output**: Stream results as they are found rather than waiting for the full loop
- **Unit tests**: Add tests with mocked API responses

## License

By contributing, you agree that your contributions will be licensed under the [Apache License 2.0](LICENSE).
