using System;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

using Moq;

using WitsmlExplorer.Api.HttpHandlers;
using WitsmlExplorer.Api.Models;
using WitsmlExplorer.Api.Repositories;

using Xunit;

namespace WitsmlExplorer.Api.Tests.HttpHandlers
{
    public class WitsmlServerHandlerTests
    {
        [Fact]
        public async Task CreateWitsmlServer_EtpOnlyServerUsesEtpUrlAsIdentityUrl()
        {
            Server persistedServer = null;
            Mock<IDocumentRepository<Server, Guid>> repository = new();
            repository
                .Setup(r => r.CreateDocumentAsync(It.IsAny<Server>()))
                .Returns((Server server) =>
                {
                    persistedServer = server;
                    return Task.FromResult(server);
                });
            Server serverToCreate = new()
            {
                Name = "ETP server",
                EtpUrl = new Uri("wss://server.example.com/etp")
            };

            IResult result =
                await WitsmlServerHandler.CreateWitsmlServer(serverToCreate,
                    repository.Object);
            Ok<Server> okResult = Assert.IsType<Ok<Server>>(result);

            Assert.Equal(StatusCodes.Status200OK, okResult.StatusCode);
            Assert.Equal(serverToCreate.EtpUrl, persistedServer.Url);
        }

        [Fact]
        public async Task CreateWitsmlServer_RejectsAnInvalidEtpEndpoint()
        {
            Mock<IDocumentRepository<Server, Guid>> repository = new();
            Server serverToCreate = new()
            {
                Name = "Invalid ETP server",
                EtpUrl = new Uri("https://server.example.com/etp")
            };

            IResult result =
                await WitsmlServerHandler.CreateWitsmlServer(serverToCreate,
                    repository.Object);

            Assert.IsType<BadRequest<string>>(result);
            repository.Verify(
                r => r.CreateDocumentAsync(It.IsAny<Server>()), Times.Never);
        }
    }
}
