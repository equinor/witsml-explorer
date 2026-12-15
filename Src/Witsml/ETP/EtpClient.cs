using System;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

using Avro.IO;
using Avro.Specific;

using Energistics.Datatypes;
using Energistics.Datatypes.Object;
using Energistics.Protocol.ChannelStreaming;

using Witsml.Data;

namespace Witsml.ETP;

/// <summary>
/// ETP v1.1 client. Establishes a session with a server, serializes and deserializes
/// ETP messages using Avro binary encoding, and dispatches them to protocol handlers.
/// Use <see cref="ConnectAsync"/> to create a connected instance. Keep the instance alive
/// for the duration of work. Session setup is not intended to be repeated per request. 
/// Each instance can only be connected once; create a new instance to reconnect.
/// </summary>
public class EtpClient : EtpWebSocketTransport, IEtpClient, ICoreProtocolHandlerContext
{
    private readonly CoreProtocolHandler _coreProtocolHandler;
    private readonly DiscoveryProtocolHandler _discoveryProtocolHandler;
    private readonly StoreProtocolHandler _storeProtocolHandler;
    private readonly StreamingProtocolHandler _streamingProtocolHandler;
    private readonly Uri _endpoint;
    private IEtpMessageLogger _messageLogger;
    private EtpServerCapabilities _serverCapabilities;
    private long _messageId;
    private DateTime _lastMessageSentUtc;
    private DateTime _lastMessageReceivedUtc;

    private EtpClient(EtpSessionOptions sessionOptions, Func<ClientWebSocket> webSocketFactory) : base(webSocketFactory)
    {
        var options = sessionOptions ?? throw new ArgumentNullException(nameof(sessionOptions));
        _endpoint = options.Endpoint;
        _coreProtocolHandler = new CoreProtocolHandler(this, options);
        _discoveryProtocolHandler = new DiscoveryProtocolHandler(this);
        _storeProtocolHandler = new StoreProtocolHandler(this);
        _streamingProtocolHandler = new StreamingProtocolHandler(this);
        SetupMessageLogging(options.LogMessages);
    }

    public static async Task<EtpClient> ConnectAsync(EtpSessionOptions sessionOptions, Func<ClientWebSocket> webSocketFactory = null, CancellationToken cancellationToken = default)
    {
        var client = new EtpClient(sessionOptions, webSocketFactory);
        await client._coreProtocolHandler.RequestSessionAsync(cancellationToken);
        client._serverCapabilities = client._coreProtocolHandler.ServerCapabilities;
        return client;
    }

    public bool IsSessionOpen => _coreProtocolHandler.IsSessionOpen;

    public Guid? SessionId => _coreProtocolHandler.SessionId;

    public TimeSpan ClientIdleTime => DateTime.UtcNow - _lastMessageSentUtc;

    public TimeSpan ServerIdleTime => DateTime.UtcNow - _lastMessageReceivedUtc;

    public Task CloseSessionAsync(string reason = "Closure requested by client", CancellationToken cancellationToken = default) =>
        _coreProtocolHandler.CloseSessionAsync(reason, cancellationToken);

    public EtpServerCapabilities GetServerCapabilities()
    {
        ThrowIfDisposed();
        return _serverCapabilities;
    }

    private void SetupMessageLogging(bool logMessages)
    {
        if (!logMessages) return;
        SetMessageLogger(new DefaultEtpMessageLogger());
    }

    public void SetMessageLogger(IEtpMessageLogger messageLogger)
    {
        _messageLogger = messageLogger;
    }

    protected override async Task OnDisposingAsync()
    {
        try
        {
            await _coreProtocolHandler.CloseSessionAsync("Disposing ETP client");
        }
        catch (Exception)
        {
        }
    }

    protected override async Task OnMessageReceivedAsync(ReadOnlyMemory<byte> payload, WebSocketMessageType messageType, CancellationToken cancellationToken)
    {
        if (messageType != WebSocketMessageType.Binary || payload.Length == 0)
        {
            return;
        }

        _lastMessageReceivedUtc = DateTime.UtcNow;

        using var stream = new MemoryStream(payload.ToArray(), writable: false);
        var decoder = new BinaryDecoder(stream);

        var headerReader = new SpecificReader<MessageHeader>(MessageHeader._SCHEMA, MessageHeader._SCHEMA);
        var header = headerReader.Read(new MessageHeader(), decoder);

        switch (header.protocol)
        {
            case CoreProtocolHandler.ProtocolId:
                await _coreProtocolHandler.TryHandleAsync(header, decoder, cancellationToken);
                break;
            case StreamingProtocolHandler.ProtocolId:
                await _streamingProtocolHandler.TryHandleAsync(header, decoder, cancellationToken);
                break;
            case DiscoveryProtocolHandler.ProtocolId:
                _discoveryProtocolHandler.TryHandle(header, decoder);
                break;
            case StoreProtocolHandler.ProtocolId:
                _storeProtocolHandler.TryHandle(header, decoder);
                break;
            default:
                LogEtpMessage("Received", header, payload.ToArray());
                break;
        }
    }

    bool ICoreProtocolHandlerContext.IsTransportOpen => IsTransportOpen;

    Task ICoreProtocolHandlerContext.OpenTransportAsync(EtpSessionOptions options, CancellationToken cancellationToken) =>
        OpenTransportAsync(options, cancellationToken);

    Task ICoreProtocolHandlerContext.CloseTransportAsync(string reason, CancellationToken cancellationToken) =>
        CloseTransportAsync(reason, cancellationToken);

    Task IProtocolHandlerContext.SendEtpMessageAsync<TBody>(int protocol, int messageType, TBody body, CancellationToken cancellationToken, long? messageId) => SendEtpMessageAsync(protocol, messageType, body, cancellationToken, messageId);
    long IProtocolHandlerContext.ReserveMessageId() => ReserveMessageId();
    void IProtocolHandlerContext.LogReceivedMessage(MessageHeader header, object body) =>
        LogEtpMessage("Received", header, body);

    private async Task SendEtpMessageAsync<TBody>(int protocol, int messageType, TBody body, CancellationToken cancellationToken, long? messageId = null) where TBody : ISpecificRecord
    {
        var resolvedMessageId = messageId ?? ReserveMessageId();

        if (_coreProtocolHandler.IsSessionClosed)
        {
            throw new InvalidOperationException("The ETP session has been permanently closed. Create a new EtpClient instance.");
        }

        var header = new MessageHeader
        {
            protocol = protocol,
            messageType = messageType,
            messageId = resolvedMessageId,
            correlationId = 0,
            messageFlags = 0
        };

        using var stream = new MemoryStream();
        var encoder = new BinaryEncoder(stream);

        var headerWriter = new SpecificWriter<MessageHeader>(MessageHeader._SCHEMA);
        headerWriter.Write(header, encoder);

        var bodyWriter = new SpecificWriter<TBody>(body.Schema);
        bodyWriter.Write(body, encoder);

        LogEtpMessage("Sent", header, body);
        await SendMessageAsync(stream.ToArray(), WebSocketMessageType.Binary, cancellationToken);
        _lastMessageSentUtc = DateTime.UtcNow;
    }

    private void LogEtpMessage(string direction, MessageHeader header, object body = null)
    {
        if (_messageLogger == null) return;
        _messageLogger.LogMessage(direction, _endpoint, header, body);
    }

    private long ReserveMessageId()
    {
        return Interlocked.Increment(ref _messageId);
    }



    public Task<IList<Resource>> GetResourcesAsync(string uri, CancellationToken cancellationToken) =>
        _discoveryProtocolHandler.GetResourcesAsync(uri, cancellationToken);

    public Task<DataObject> GetObjectAsync(string uri, CancellationToken cancellationToken) =>
        _storeProtocolHandler.GetObjectAsync(uri, cancellationToken);

    public Task<WitsmlLog> GetLogHeaderAsync(string uri, CancellationToken cancellationToken) =>
        _storeProtocolHandler.GetLogHeaderAsync(uri, cancellationToken);

    public Task<IWitsmlObjectList> GetObjectAsWitsmlAsync(string uri, CancellationToken cancellationToken) =>
        _storeProtocolHandler.GetObjectAsWitsmlAsync(uri, cancellationToken);

    public Task<T> GetObjectAsWitsmlAsync<T>(string uri, CancellationToken cancellationToken) where T : IWitsmlQueryType, new() =>
        _storeProtocolHandler.GetObjectAsWitsmlAsync<T>(uri, cancellationToken);

    public Task PutObjectAsync(DataObject dataObject, CancellationToken cancellationToken) =>
        _storeProtocolHandler.PutObjectAsync(dataObject, cancellationToken);

    public Task PutObjectAsWitsmlAsync<T>(string uri, string contentType, T witsmlObject, CancellationToken cancellationToken) where T : IWitsmlQueryType =>
        _storeProtocolHandler.PutObjectAsWitsmlAsync(uri, contentType, witsmlObject, cancellationToken);

    public Task DeleteObjectAsync(string uri, CancellationToken cancellationToken) =>
        _storeProtocolHandler.DeleteObjectAsync(uri, cancellationToken);

    public Task<Dictionary<long, ChannelMetadata>> GetChannelMetadataAsync(List<string> emls, CancellationToken? cancellationToken) =>
        _streamingProtocolHandler.GetChannelMetadataAsync(emls, cancellationToken);


    public Task<List<ChannelData>> GetChannelRangeDataAsync(List<long> channelIds, long start, long end, int maxRows, CancellationToken? cancellationToken) =>
        _streamingProtocolHandler.GetChannelRangeDataAsync(channelIds, start, end, maxRows, cancellationToken);

    public Task StartStreamAsync(string streamId, List<long> channelIds, long? startIndex, CancellationToken? cancellationToken) =>
        _streamingProtocolHandler.StartStreamAsync(streamId, channelIds, startIndex, cancellationToken);

    public Task<List<ChannelData>> ReadStreamedDataAsync(string streamId, CancellationToken? cancellationToken) =>
        _streamingProtocolHandler.ReadStreamedDataAsync(streamId, cancellationToken);
    public Task StopStreamAsync(string streamId, CancellationToken? cancellationToken) =>
        _streamingProtocolHandler.StopStreamAsync(streamId, cancellationToken);

}
