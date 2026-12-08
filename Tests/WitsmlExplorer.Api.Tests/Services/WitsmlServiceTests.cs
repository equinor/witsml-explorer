using System.Threading.Tasks;

using Moq;

using WitsmlExplorer.Api.Middleware;
using WitsmlExplorer.Api.Services;

using Xunit;

namespace WitsmlExplorer.Api.Tests.Services
{
    public class WitsmlServiceTests
    {
        [Fact]
        public async Task Constructor_SoapEndpointNotConfigured_DefersFailureUntilSoapIsUsed()
        {
            Mock<IWitsmlClientProvider> provider = new();
            provider.Setup(p => p.GetClient())
                .Throws(new WitsmlClientProviderException("No SOAP endpoint is configured for the target server.", 400, ServerType.Target));

            WellService service = new(provider.Object);

            provider.Verify(p => p.GetClient(), Times.Never);
            await Assert.ThrowsAsync<WitsmlClientProviderException>(() => service.GetWells());
        }
    }
}
