using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Energistics.Datatypes.ChannelData;
using Energistics.Datatypes.Object;
using Energistics.Protocol.ChannelStreaming;

using Witsml.Data;

namespace Witsml.ETP;

public interface IEtpClient : IAsyncDisposable
{
    bool IsSessionOpen { get; }
    Guid? SessionId { get; }
    TimeSpan ClientIdleTime { get; }
    TimeSpan ServerIdleTime { get; }
    TimeSpan IdleTime => ClientIdleTime < ServerIdleTime ? ClientIdleTime : ServerIdleTime;

    // Protocol 0 (Core)
    Task CloseSessionAsync(string reason, CancellationToken cancellationToken);
    EtpServerCapabilities GetServerCapabilities();

    // Protocol 3 (Discovery)
    Task<IList<Resource>> GetResourcesAsync(string uri, CancellationToken cancellationToken);

    // Protocol 4 (Store)
    Task<DataObject> GetObjectAsync(string uri, CancellationToken cancellationToken);
    Task<WitsmlLog> GetLogHeaderAsync(string uri, CancellationToken cancellationToken);
    Task<IWitsmlObjectList> GetObjectAsWitsmlAsync(string uri, CancellationToken cancellationToken);
    Task<T> GetObjectAsWitsmlAsync<T>(string uri, CancellationToken cancellationToken) where T : IWitsmlQueryType, new();
    Task PutObjectAsync(DataObject dataObject, CancellationToken cancellationToken);
    Task PutObjectAsWitsmlAsync<T>(string uri, string contentType, T witsmlObject, CancellationToken cancellationToken) where T : IWitsmlQueryType;
    Task DeleteObjectAsync(string uri, CancellationToken cancellationToken);

    // Protocol 1 (ChannelStreaming)
    Task<Dictionary<long, ChannelMetadata>> GetChannelMetadataAsync(List<string> emls, CancellationToken? cancellationToken);
    Task<List<ChannelData>> GetChannelRangeDataAsync(List<long> channelIds, long start, long end, int MaxRows, CancellationToken? cancellationToken);

    Task StartStreamAsync(string streamId, List<long> channelIds, long? startIndex, CancellationToken? cancellationToken);
    Task<List<ChannelData>> ReadStreamedDataAsync(string streamId, CancellationToken? cancellationToken);
    Task StopStreamAsync(string streamId, CancellationToken? cancellationToken);
};
