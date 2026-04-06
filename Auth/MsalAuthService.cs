using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Broker;
using Microsoft.Identity.Client.Extensions.Msal;

namespace RetrievalLoop.Auth;

public sealed class MsalAuthService : IDisposable
{
    private static readonly string[] SharePointScopes = ["Files.Read.All", "Sites.Read.All"];
    private static readonly string[] ExternalItemScopes = ["ExternalItem.Read.All"];
    private static readonly HashSet<string> TenantAliases =
        ["common", "organizations", "consumers"];

    private readonly string _clientId;
    private readonly string _tenantId;
    private readonly SemaphoreSlim _appLock = new(1, 1);
    private volatile IPublicClientApplication? _app;
    private volatile bool _useBroker;
    private string? _preferredAccountId;

    public MsalAuthService(string clientId, string tenantId = "organizations")
    {
        _clientId = clientId;
        _tenantId = tenantId;
        _useBroker = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
    }

    public async Task<string> GetTokenAsync(
        string dataSource,
        CancellationToken ct = default,
        bool forceRefresh = false)
    {
        var scopes = GetScopesForDataSource(dataSource);

        if (_useBroker)
        {
            try
            {
                return await AcquireTokenCoreAsync(scopes, ct, forceRefresh);
            }
            catch (Exception ex) when (IsBrokerError(ex))
            {
                Console.Error.WriteLine("[Auth] Broker unavailable, falling back to browser auth...");
                await _appLock.WaitAsync(ct);
                try
                {
                    _useBroker = false;
                    _app = null;
                }
                finally
                {
                    _appLock.Release();
                }
            }
        }

        return await AcquireTokenCoreAsync(scopes, ct, forceRefresh);
    }

    private async Task<string> AcquireTokenCoreAsync(
        string[] scopes,
        CancellationToken ct,
        bool forceRefresh = false)
    {
        var app = await GetOrCreateAppAsync();

        // Try silent auth from cache
        var account = await SelectCachedAccountAsync(app);

        if (account is not null)
        {
            try
            {
                var silentBuilder = app.AcquireTokenSilent(scopes, account);
                if (forceRefresh)
                    silentBuilder = silentBuilder.WithForceRefresh(true);
                var silent = await silentBuilder.ExecuteAsync(ct);
                RememberAccount(silent.Account);
                return silent.AccessToken;
            }
            catch (MsalUiRequiredException) { }
        }

        // Try OS account via broker if enabled
        if (_useBroker && account is null)
        {
            try
            {
                var brokerBuilder = app.AcquireTokenSilent(scopes, PublicClientApplication.OperatingSystemAccount);
                if (forceRefresh)
                    brokerBuilder = brokerBuilder.WithForceRefresh(true);
                var brokerSilent = await brokerBuilder.ExecuteAsync(ct);
                RememberAccount(brokerSilent.Account);
                return brokerSilent.AccessToken;
            }
            catch (MsalUiRequiredException) { }
        }

        // Interactive (browser or broker dialog)
        var interactive = await app.AcquireTokenInteractive(scopes).ExecuteAsync(ct);
        RememberAccount(interactive.Account);
        return interactive.AccessToken;
    }

    private async Task<IAccount?> SelectCachedAccountAsync(IPublicClientApplication app)
    {
        var candidates = FilterAccounts(await app.GetAccountsAsync()).ToList();

        if (_preferredAccountId is not null)
        {
            var preferred = candidates.FirstOrDefault(account =>
                string.Equals(account.HomeAccountId?.Identifier, _preferredAccountId, StringComparison.OrdinalIgnoreCase));
            if (preferred is not null)
                return preferred;
        }

        if (candidates.Count == 1)
            return candidates[0];

        if (candidates.Count > 1)
        {
            Console.Error.WriteLine(
                "[Auth] Multiple cached accounts match the current configuration; interactive sign-in will be used.");
        }

        return null;
    }

    private IEnumerable<IAccount> FilterAccounts(IEnumerable<IAccount> accounts)
    {
        if (TenantAliases.Contains(_tenantId))
            return accounts;

        return accounts.Where(account =>
            string.Equals(account.HomeAccountId?.TenantId, _tenantId, StringComparison.OrdinalIgnoreCase));
    }

    private static string[] GetScopesForDataSource(string dataSource) => dataSource switch
    {
        "sharePoint" or "oneDriveBusiness" => SharePointScopes,
        "externalItem" => ExternalItemScopes,
        _ => throw new ArgumentOutOfRangeException(nameof(dataSource), dataSource, "Unsupported data source")
    };

    public void Dispose() => _appLock.Dispose();

    private void RememberAccount(IAccount? account)
    {
        if (account?.HomeAccountId?.Identifier is { Length: > 0 } identifier)
            _preferredAccountId = identifier;
    }

    private async Task<IPublicClientApplication> GetOrCreateAppAsync()
    {
        if (_app is not null) return _app;

        await _appLock.WaitAsync();
        try
        {
            if (_app is not null) return _app;

            var builder = PublicClientApplicationBuilder.Create(_clientId)
                .WithAuthority(AzureCloudInstance.AzurePublic, _tenantId)
                .WithRedirectUri("http://localhost");

            if (_useBroker)
            {
                var brokerOpts = new BrokerOptions(BrokerOptions.OperatingSystems.Windows | BrokerOptions.OperatingSystems.OSX);
                builder.WithBroker(brokerOpts);
            }

            var app = builder.Build();
            await RegisterTokenCacheAsync(app);

            _app = app;
            return app;
        }
        finally
        {
            _appLock.Release();
        }
    }

    private static bool IsBrokerError(Exception ex)
    {
        // Check the full exception chain for broker-related errors
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current.Message.Contains("Broker", StringComparison.OrdinalIgnoreCase)
                || current.Message.Contains("MSALErrorDomain", StringComparison.OrdinalIgnoreCase))
                return true;

            if (current is MsalClientException msal && msal.ErrorCode == "broker_error")
                return true;
        }
        return false;
    }

    private static async Task RegisterTokenCacheAsync(IPublicClientApplication app)
    {
        var cacheDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RetrievalLoop");
        Directory.CreateDirectory(cacheDir);

        var storageProps = new StorageCreationPropertiesBuilder("retrieval-loop.cache", cacheDir)
            .WithMacKeyChain("RetrievalLoop", "MSALCache")
            .WithLinuxKeyring("retrieval-loop", "default", "MSAL token cache",
                new KeyValuePair<string, string>("app", "retrieval-loop"),
                new KeyValuePair<string, string>("version", "1"))
            .Build();

        var cacheHelper = await MsalCacheHelper.CreateAsync(storageProps);
        cacheHelper.RegisterCache(app.UserTokenCache);
    }
}
