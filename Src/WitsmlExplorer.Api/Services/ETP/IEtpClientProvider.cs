
using System.Threading;
using System.Threading.Tasks;

using Witsml.ETP;

namespace WitsmlExplorer.Api.Services.ETP
{
    public interface IEtpClientProvider
    {
        Task<IEtpClient> GetClient(CancellationToken cancellationToken);
        Task<EtpClientContext> GetClientContext(CancellationToken cancellationToken);
        Task<IEtpClient> GetSourceClient(CancellationToken cancellationToken);
    }

    // Plain class (not a record) so assembly scanning does not register it via IEquatable<>.
    public sealed class EtpClientContext
    {
        public EtpClientContext(SessionKey sessionKey, IEtpClient client)
        {
            SessionKey = sessionKey;
            Client = client;
        }

        public SessionKey SessionKey { get; }
        public IEtpClient Client { get; }
    }
}
