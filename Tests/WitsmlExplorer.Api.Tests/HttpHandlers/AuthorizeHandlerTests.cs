using System;
using System.Net.Http;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging;

using Moq;

using WitsmlExplorer.Api.Configuration;
using WitsmlExplorer.Api.HttpHandlers;
using WitsmlExplorer.Api.Models;
using WitsmlExplorer.Api.Services;

using Xunit;

namespace WitsmlExplorer.Api.Tests.HttpHandlers
{
    public class AuthorizeHandlerTests
    {
        [Fact]
        public async Task
            VerifyUserIsLoggedIn_AutoFallsBackToSoapWhenEtpIsUnavailable()
        {
            Uri serverUrl = new("http://server.example.com");
            ServerCredentials etpCredentials = new()
            {
                Host = new Uri("wss://server.example.com/etp"),
                UserId = "user",
                Password = "password"
            };
            ServerCredentials soapCredentials = new()
            {
                Host = serverUrl,
                UserId = "user",
                Password = "password"
            };
            Mock<ICredentialsService> credentialsService = new();
            credentialsService
                .Setup(service => service.IsEtpEndpointConfigured(serverUrl))
                .ReturnsAsync(true);
            credentialsService
                .Setup(service => service.GetEtpCredentials(
                    It.IsAny<IEssentialHeaders>(), serverUrl.ToString(),
                    "user"))
                .ReturnsAsync(etpCredentials);
            credentialsService
                .Setup(service => service.VerifyEtpCredentials(etpCredentials))
                .ThrowsAsync(new HttpRequestException("ETP is unavailable"));
            credentialsService
                .Setup(service => service.GetSoapCredentials(
                    It.IsAny<IEssentialHeaders>(), serverUrl.ToString(),
                    "user"))
                .Returns(soapCredentials);
            credentialsService
                .Setup(service =>
                    service.VerifySoapCredentials(soapCredentials))
                .Returns(Task.CompletedTask);
            Mock<ILoggerFactory> loggerFactory = new();
            loggerFactory
                .Setup(factory => factory.CreateLogger(It.IsAny<string>()))
                .Returns(new Mock<ILogger>().Object);
            DefaultHttpContext httpContext = new();
            httpContext.Request.Headers[EssentialHeaders.WitsmlProtocolHeader] =
                WitsmlProtocol.Auto.ToString();

            IResult result = await AuthorizeHandler.VerifyUserIsLoggedIn(
                new ConnectionInformation
                {
                    ServerUrl = serverUrl,
                    UserName = "user"
                },
                httpContext,
                credentialsService.Object,
                loggerFactory.Object);

            Assert.IsType<Ok>(result);
            credentialsService.Verify(
                service => service.VerifySoapCredentials(soapCredentials),
                Times.Once);
        }

        [Fact]
        public async Task VerifyUserIsLoggedIn_EtpUsesDirectEtpEndpoint()
        {
            Uri etpServerUrl = new("wss://unsaved.etp.url.com/petrovault/etp");
            ServerCredentials etpCredentials = new()
            {
                Host = etpServerUrl,
                UserId = "user",
                Password = "password"
            };
            Mock<ICredentialsService> credentialsService = new();
            credentialsService
                .Setup(service => service.IsEtpEndpointConfigured(etpServerUrl))
                .ReturnsAsync(true);
            credentialsService
                .Setup(service => service.GetEtpCredentials(
                    It.IsAny<IEssentialHeaders>(), etpServerUrl.ToString(),
                    "user"))
                .ReturnsAsync(etpCredentials);
            credentialsService
                .Setup(service => service.VerifyEtpCredentials(etpCredentials))
                .Returns(Task.CompletedTask);
            Mock<ILoggerFactory> loggerFactory = new();
            DefaultHttpContext httpContext = new();
            httpContext.Request.Headers[EssentialHeaders.WitsmlProtocolHeader] =
                WitsmlProtocol.Etp.ToString();

            IResult result = await AuthorizeHandler.VerifyUserIsLoggedIn(
                new ConnectionInformation
                {
                    ServerUrl = etpServerUrl,
                    UserName = "user"
                },
                httpContext,
                credentialsService.Object,
                loggerFactory.Object);

            Assert.IsType<Ok>(result);
            credentialsService.Verify(
                service => service.VerifyEtpCredentials(etpCredentials),
                Times.Once);
            credentialsService.Verify(
                service =>
                    service.VerifySoapCredentials(
                        It.IsAny<ServerCredentials>()),
                Times.Never);
        }
    }
}
