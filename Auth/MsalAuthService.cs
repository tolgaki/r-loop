using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Broker;
using Microsoft.Identity.Client.Extensions.Msal;

namespace RetrievalLoop.Auth;

public sealed class MsalAuthService
{
    private static readonly string[] Scopes = ["Files.Read.All", "Sites.Read.All"];

    private readonly string _clientId;
    private readonly string _tenantId;
    private IPublicClientApplication? _app;
    private bool _useBroker;

    public MsalAuthService(string clientId, string tenantId = "organizations")
    {
        _clientId = clientId;
        _tenantId = tenantId;
        _useBroker = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
    }

    public async Task<string> GetTokenAsync(CancellationToken ct = default)
    {
        if (_useBroker)
        {
            try
            {
                return await AcquireTokenCoreAsync(ct);
            }
            catch (Exception ex) when (IsBrokerError(ex))
            {
                Console.Error.WriteLine("[Auth] Broker unavailable, falling back to browser auth...");
                _useBroker = false;
                _app = null;
            }
        }

        return await AcquireTokenCoreAsync(ct);
    }

    private async Task<string> AcquireTokenCoreAsync(CancellationToken ct)
    {
        var app = await GetOrCreateAppAsync();

        // Try silent auth from cache
        var accounts = await app.GetAccountsAsync();
        var account = accounts.FirstOrDefault();

        if (account is not null)
        {
            try
            {
                var silent = await app.AcquireTokenSilent(Scopes, account).ExecuteAsync(ct);
                return silent.AccessToken;
            }
            catch (MsalUiRequiredException) { }
        }

        // Try OS account via broker if enabled
        if (_useBroker)
        {
            try
            {
                var brokerSilent = await app.AcquireTokenSilent(Scopes, PublicClientApplication.OperatingSystemAccount)
                    .ExecuteAsync(ct);
                return brokerSilent.AccessToken;
            }
            catch (MsalUiRequiredException) { }
        }

        // Interactive (browser or broker dialog)
        var interactive = await app.AcquireTokenInteractive(Scopes).ExecuteAsync(ct);
        return interactive.AccessToken;
    }

    private async Task<IPublicClientApplication> GetOrCreateAppAsync()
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
