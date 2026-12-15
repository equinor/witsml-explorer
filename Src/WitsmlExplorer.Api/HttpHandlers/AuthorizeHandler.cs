using System;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;

using Witsml;

using WitsmlExplorer.Api.Configuration;
using WitsmlExplorer.Api.Middleware;
using WitsmlExplorer.Api.Models;
using WitsmlExplorer.Api.Services;
using WitsmlExplorer.Api.Services.ETP;

namespace WitsmlExplorer.Api.HttpHandlers
{
    public static class AuthorizeHandler
    {
        public static async Task<IResult> Authorize([FromQuery(Name = "keep")] bool keep, [FromServices] ICredentialsService credentialsService, HttpContext httpContext)
        {
            EssentialHeaders eh = new(httpContext?.Request);
            bool success = await credentialsService.VerifyAndCacheCredentials(eh, keep, httpContext);
            if (success)
            {
                return TypedResults.Ok();
            }
            return TypedResults.Unauthorized();
        }

        public static async Task<IResult> Deauthorize(IConfiguration configuration, HttpContext httpContext, [FromServices] ICredentialsService credentialsService, [FromServices] IEtpLogService etpLogService, CancellationToken cancellationToken)
        {
            bool useOAuth2 = StringHelpers.ToBoolean(configuration[ConfigConstants.OAuth2Enabled]);
            EssentialHeaders eh = new(httpContext?.Request);
            if (!useOAuth2)
            {
                httpContext.Response.Cookies.Delete(EssentialHeaders.CookieName);
            }
            string cacheId = credentialsService.GetCacheId(eh);
            credentialsService.RemoveCachedCredentials(cacheId);
            await etpLogService.ClearStreamsForUser(cacheId, cancellationToken);

            return TypedResults.Ok();
        }

        public static string GenerateToken(IConfiguration configuration, HttpRequest request, [FromServices] ICredentialsService credentialsService)
        {
            EssentialHeaders eh = new(request);
            string sub = credentialsService.GetClaimFromToken(eh.GetBearerToken(), "sub");

            SymmetricSecurityKey securityKey = new(Encoding.UTF8.GetBytes(configuration[ConfigConstants.NotificationsKey]));
            SigningCredentials credentials = new(securityKey, SecurityAlgorithms.HmacSha256);
            Claim[] claims = new[]
            {
                new Claim("sub", sub),
            };
            JwtSecurityToken token = new(
                claims: claims,
                expires: DateTime.Now.AddDays(1),
                signingCredentials: credentials);
            return new JwtSecurityTokenHandler().WriteToken(token);
        }

        public static async Task<IResult> VerifyUserIsLoggedIn(ConnectionInformation connectionInfo, HttpContext httpContext, [FromServices] ICredentialsService credentialsService, [FromServices] ILoggerFactory loggerFactory)
        {
            EssentialHeaders eh = new(httpContext?.Request);

            try
            {
                if (eh.WitsmlProtocol != WitsmlProtocol.Soap
                    && await credentialsService.IsEtpEndpointConfigured(connectionInfo.ServerUrl))
                {
                    ServerCredentials etpCredentials = await credentialsService.GetEtpCredentials(eh, connectionInfo.ServerUrl.ToString(), connectionInfo.UserName);
                    if (etpCredentials != null)
                    {
                        try
                        {
                            await credentialsService.VerifyEtpCredentials(etpCredentials);
                            return TypedResults.Ok();
                        }
                        catch (Exception exception) when (
                            eh.WitsmlProtocol == WitsmlProtocol.Auto
                            && EtpConnectionUnavailable.IsUnavailable(exception))
                        {
                            loggerFactory.CreateLogger(nameof(AuthorizeHandler)).LogWarning(exception,
                                "ETP user verification failed for {server}. Falling back to SOAP.",
                                connectionInfo.ServerUrl);
                        }
                    }
                }

                if (eh.WitsmlProtocol == WitsmlProtocol.Etp)
                    return TypedResults.Unauthorized();

                ServerCredentials soapCredentials = credentialsService.GetSoapCredentials(eh, connectionInfo.ServerUrl.ToString(), connectionInfo.UserName);
                if (soapCredentials == null)
                {
                    return TypedResults.Unauthorized();
                }

                await credentialsService.VerifySoapCredentials(soapCredentials);
            }
            catch (Exception)
            {
                return TypedResults.Unauthorized();
            }

            return TypedResults.Ok();
        }
    }
}
