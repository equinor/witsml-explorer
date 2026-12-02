using System;
using System.Net.Http;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

using Moq;

using WitsmlExplorer.Api.HttpHandlers;
using WitsmlExplorer.Api.Middleware;
using WitsmlExplorer.Api.Models;
using WitsmlExplorer.Api.Services;

using Xunit;

namespace WitsmlExplorer.Api.Tests.Services
{
    public class ProtocolCoordinatorTests
    {
        private readonly ProtocolCoordinator _protocolCoordinator =
            new(new Mock<ILogger<ProtocolCoordinator>>().Object);

        [Fact]
        public async Task ExecuteOkAsync_AutoUsesEtpWhenAvailable()
        {
            DefaultHttpContext httpContext = new();

            await _protocolCoordinator.ExecuteOkAsync(
                httpContext,
                WitsmlProtocol.Auto,
                () => Task.FromResult("soap"),
                () => Task.FromResult("etp"));

            Assert.Equal(nameof(WitsmlProtocol.Etp),
                httpContext.Response.Headers[EssentialHeaders.WitsmlProtocolHeader]);
        }

        [Fact]
        public async Task ExecuteOkAsync_AutoFallsBackToSoapWhenEtpIsUnavailable()
        {
            DefaultHttpContext httpContext = new();
            bool soapCalled = false;

            await _protocolCoordinator.ExecuteOkAsync(
                httpContext,
                WitsmlProtocol.Auto,
                () =>
                {
                    soapCalled = true;
                    return Task.FromResult("soap");
                },
                () => Task.FromException<string>(
                    new HttpRequestException("ETP endpoint is unavailable")));

            Assert.True(soapCalled);
            Assert.Equal(nameof(WitsmlProtocol.Soap),
                httpContext.Response.Headers[EssentialHeaders.WitsmlProtocolHeader]);
        }

        [Fact]
        public async Task ExecuteAsync_AutoDoesNotFallbackForAnEtpRequestError()
        {
            bool soapCalled = false;

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _protocolCoordinator.ExecuteAsync(
                    WitsmlProtocol.Auto,
                    () =>
                    {
                        soapCalled = true;
                        return Task.FromResult("soap");
                    },
                    () => Task.FromException<string>(
                        new InvalidOperationException("ETP request failed"))));

            Assert.False(soapCalled);
        }

        [Fact]
        public async Task ExecuteAsync_ExplicitEtpDoesNotFallbackToSoap()
        {
            bool soapCalled = false;

            await Assert.ThrowsAsync<EtpEndpointNotConfiguredException>(() =>
                _protocolCoordinator.ExecuteAsync(
                    WitsmlProtocol.Etp,
                    () =>
                    {
                        soapCalled = true;
                        return Task.FromResult("soap");
                    },
                    () => Task.FromException<string>(
                        new EtpEndpointNotConfiguredException(
                            "No ETP endpoint is configured."))));

            Assert.False(soapCalled);
        }
    }
}
