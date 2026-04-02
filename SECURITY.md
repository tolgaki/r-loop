# Security Policy

## Reporting a Vulnerability

If you discover a security vulnerability, please report it responsibly:

1. **Do not** open a public GitHub issue for security vulnerabilities
2. Email the maintainers with a description of the vulnerability, steps to reproduce, and any potential impact
3. Allow reasonable time for the issue to be addressed before any public disclosure

## Security Considerations

### Authentication Tokens

- OAuth tokens are cached locally using platform-specific secure storage (macOS Keychain, Windows DPAPI, Linux Keyring)
- Token cache files are stored in `~/.local/share/RetrievalLoop/` (varies by OS)
- Tokens are scoped to `Files.Read.All` and `Sites.Read.All` (read-only)
- No tokens are logged or written to stdout

### API Keys

- The `OPENAI_API_KEY` is read from environment variables only -- never from files checked into source control
- API keys are not logged or included in error messages

### Data Handling

- All data retrieved from Microsoft 365 is subject to the tenant's access controls and sensitivity labels
- The Copilot Retrieval API enforces permission trimming -- users only see content they have access to
- Retrieved content is passed to the OpenAI API for relevance evaluation. Review your organization's data handling policies regarding third-party AI services
- Final output may contain sensitive document extracts -- handle accordingly

### Dependencies

This project relies on official Microsoft and OpenAI packages. Keep dependencies up to date:

```bash
dotnet list package --outdated
```
