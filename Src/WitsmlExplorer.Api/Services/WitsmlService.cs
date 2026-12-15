using System.Net;

using Witsml;

using WitsmlExplorer.Api.Middleware;

namespace WitsmlExplorer.Api.Services
{
    public class WitsmlService
    {
        private readonly IWitsmlClientProvider _witsmlClientProvider;
        private IWitsmlClient _client;

        // Resolved lazily so ETP-only requests can construct SOAP-backed services without a SOAP endpoint.
        protected IWitsmlClient _witsmlClient => _client ??= _witsmlClientProvider.GetClient() ?? throw new WitsmlClientProviderException($"No WITSML access", (int)HttpStatusCode.Unauthorized, ServerType.Target);

        protected WitsmlService(IWitsmlClientProvider witsmlClientProvider)
        {
            _witsmlClientProvider = witsmlClientProvider;
        }
    }
}
