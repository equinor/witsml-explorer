using System;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

using Witsml;
using Witsml.Data;

using WitsmlExplorer.Api.Configuration;
using WitsmlExplorer.Api.HttpHandlers;
using WitsmlExplorer.Api.Middleware;

namespace WitsmlExplorer.Api.Services
{
    public interface IWitsmlClientProvider
    {
        IWitsmlClient GetClient();
        IWitsmlClient GetSourceClient();
    }

    public class WitsmlClientProvider : IWitsmlClientProvider
    {

        private ServerCredentials _targetCreds;
        private ServerCredentials _sourceCreds;
        private WitsmlClient _witsmlClient;
        private WitsmlClient _witsmlSourceClient;
        private readonly WitsmlClientCapabilities _clientCapabilities;
        private readonly EssentialHeaders _httpHeaders;
        private readonly ICredentialsService _credentialsService;
        private readonly bool _logQueries;
        private readonly bool _enableHttp;

        public WitsmlClientProvider(IConfiguration configuration, IHttpContextAccessor httpContextAccessor, ICredentialsService credentialsService, IOptions<WitsmlClientCapabilities> witsmlClientCapabilities)
        {
            if (httpContextAccessor.HttpContext?.Request.Headers[EssentialHeaders.WitsmlTargetServer].Count == 0)
            {
                return;
            }
            _clientCapabilities = witsmlClientCapabilities?.Value ?? throw new ArgumentException("WitsmlClientCapabilities missing");
            _httpHeaders = new EssentialHeaders(httpContextAccessor?.HttpContext?.Request);
            _credentialsService = credentialsService ?? throw new ArgumentException("CredentialsService missing");
            _logQueries = StringHelpers.ToBoolean(configuration[ConfigConstants.LogQueries]);
            _enableHttp = StringHelpers.ToBoolean(configuration[ConfigConstants.EnableHttp]);
        }

        internal WitsmlClientProvider(IConfiguration configuration)
        {
            (string serverUrl, string username, string password) = GetCredentialsFromConfiguration(configuration);
            _witsmlClient = new WitsmlClient(
                options =>
                {
                    options.Hostname = serverUrl;
                    options.Credentials = new WitsmlCredentials(username, password);
                    options.LogQueries = true;
                    options.EnableHttp = _enableHttp;
                });
        }

        private static (string, string, string) GetCredentialsFromConfiguration(IConfiguration configuration)
        {
            string serverUrl = configuration["Witsml:Host"];
            string username = configuration["Witsml:Username"];
            string password = configuration["Witsml:Password"];

            return (serverUrl, username, password);
        }

        public IWitsmlClient GetClient()
        {
            if (_witsmlClient == null)
            {
                EnsureSoapEndpointConfigured(_httpHeaders.TargetServer, ServerType.Target);
                _targetCreds = _credentialsService.GetSoapCredentials(_httpHeaders, _httpHeaders.TargetServer, _httpHeaders.TargetUsername);
                _witsmlClient = (_targetCreds != null && !_targetCreds.IsNullOrEmpty())
                    ? new WitsmlClient(options =>
                    {
                        options.Hostname = _httpHeaders.TargetServer;
                        options.Credentials = new WitsmlCredentials(_targetCreds.UserId, _targetCreds.Password);
                        options.ClientCapabilities = _clientCapabilities;
                        options.LogQueries = _logQueries;
                        options.EnableHttp = _enableHttp;
                        options.RequestTimeOut = TimeSpan.FromSeconds(CommonConstants.DefaultClientRequestTimeOutSeconds);
                    })
                    : null;
            }
            return _witsmlClient;
        }

        public IWitsmlClient GetSourceClient()
        {
            if (_witsmlSourceClient == null)
            {
                EnsureSoapEndpointConfigured(_httpHeaders.SourceServer, ServerType.Source);
                _sourceCreds = _credentialsService.GetSoapCredentials(_httpHeaders, _httpHeaders.SourceServer, _httpHeaders.SourceUsername);
                _witsmlSourceClient = (_sourceCreds != null && !_sourceCreds.IsNullOrEmpty())
                    ? new WitsmlClient(options =>
                    {
                        options.Hostname = _httpHeaders.SourceServer;
                        options.Credentials = new WitsmlCredentials(_sourceCreds.UserId, _sourceCreds.Password);
                        options.ClientCapabilities = _clientCapabilities;
                        options.LogQueries = _logQueries;
                        options.EnableHttp = _enableHttp;
                        options.RequestTimeOut = TimeSpan.FromSeconds(CommonConstants.DefaultClientRequestTimeOutSeconds);
                    })
                    : null;
            }
            return _witsmlSourceClient;
        }

        private static void EnsureSoapEndpointConfigured(string serverUrl, ServerType serverType)
        {
            if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out Uri uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new WitsmlClientProviderException(
                    $"No SOAP endpoint is configured for the {serverType.ToString().ToLowerInvariant()} server.",
                    (int)System.Net.HttpStatusCode.BadRequest,
                    serverType);
            }
        }
    }

}
