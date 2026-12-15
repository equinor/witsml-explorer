using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

using WitsmlExplorer.Api.Models;
using WitsmlExplorer.Api.Repositories;
using WitsmlExplorer.Api.Services;

namespace WitsmlExplorer.Api.HttpHandlers
{
    public static class WitsmlServerHandler
    {
        [Produces(typeof(IEnumerable<Connection>))]
        public static async Task<IResult> GetWitsmlServers([FromServices] IDocumentRepository<Server, Guid> witsmlServerRepository, HttpContext httpContext, ICredentialsService credentialsService)
        {
            EssentialHeaders httpHeaders = new(httpContext?.Request);
            IEnumerable<Server> servers = await witsmlServerRepository.GetDocumentsAsync();
            IEnumerable<Connection> credentials = await Task.WhenAll(servers.Select(async (server) =>
                new Connection(server)
                {
                    Usernames = await credentialsService.GetLoggedInUsernames(httpHeaders, server.Url)
                }).ToList());
            return TypedResults.Ok(credentials);
        }

        [Produces(typeof(Server))]
        public static async Task<IResult> CreateWitsmlServer(Server witsmlServer, [FromServices] IDocumentRepository<Server, Guid> witsmlServerRepository)
        {
            if (!NormalizeAndValidateUrls(witsmlServer))
                return TypedResults.BadRequest("Provide a valid SOAP endpoint (http/https) or ETP endpoint (wss).");
            Server inserted = await witsmlServerRepository.CreateDocumentAsync(witsmlServer);
            return TypedResults.Ok(inserted);
        }

        [Produces(typeof(Server))]
        public static async Task<IResult> UpdateWitsmlServer(Guid witsmlServerId, Server witsmlServer, [FromServices] IDocumentRepository<Server, Guid> witsmlServerRepository)
        {

            if (!NormalizeAndValidateUrls(witsmlServer))
                return TypedResults.BadRequest("Provide a valid SOAP endpoint (http/https) or ETP endpoint (wss).");
            Server updatedServer = await witsmlServerRepository.UpdateDocumentAsync(witsmlServerId, witsmlServer);
            return TypedResults.Ok(updatedServer);
        }

        private static bool NormalizeAndValidateUrls(Server witsmlServer)
        {
            Uri soapUrl = witsmlServer.Url;
            Uri etpUrl = witsmlServer.EtpUrl;
            bool hasValidSoapUrl = IsSoapUrl(soapUrl);
            bool hasValidEtpUrl = IsEtpUrl(etpUrl);

            if (etpUrl != null && !hasValidEtpUrl)
                return false;

            if (soapUrl != null && !hasValidSoapUrl
                && !(hasValidEtpUrl && soapUrl.Equals(etpUrl)))
                return false;

            if (!hasValidSoapUrl && !hasValidEtpUrl)
                return false;

            if (!hasValidSoapUrl)
                witsmlServer.Url = etpUrl;

            return true;
        }

        private static bool IsSoapUrl(Uri uri)
        {
            return uri?.IsAbsoluteUri == true
                   && (uri.Scheme == Uri.UriSchemeHttp
                       || uri.Scheme == Uri.UriSchemeHttps);
        }

        private static bool IsEtpUrl(Uri uri)
        {
            return uri?.IsAbsoluteUri == true && uri.Scheme == Uri.UriSchemeWss;
        }

        [ProducesResponseType(StatusCodes.Status204NoContent)]
        public static async Task<IResult> DeleteWitsmlServer(Guid witsmlServerId, [FromServices] IDocumentRepository<Server, Guid> witsmlServerRepository)
        {
            await witsmlServerRepository.DeleteDocumentAsync(witsmlServerId);
            return TypedResults.NoContent();
        }
    }
}
