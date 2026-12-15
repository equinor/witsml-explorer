using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

using Avro.IO;
using Avro.Specific;

using Energistics.Datatypes;
using Energistics.Datatypes.Object;
using Energistics.Protocol.Core;
using Energistics.Protocol.Store;

using Witsml.Data;
using Witsml.Data.DataWorkOrder;
using Witsml.Data.MudLog;
using Witsml.Data.Rig;
using Witsml.Data.Tubular;
using Witsml.Xml;

namespace Witsml.ETP;

internal sealed class StoreProtocolHandler
{
    internal const int ProtocolId = 4;
    internal const int GetObjectMessageType = 1;
    internal const int PutObjectMessageType = 2;
    internal const int DeleteObjectMessageType = 3;
    internal const int GetObjectResponseMessageType = 4;

    private static readonly Regex ContentTypeTypeRegex = new(@"(?:^|;)type=(?<type>[^;]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly IProtocolHandlerContext _clientContext;
    private readonly ConcurrentDictionary<long, PendingGetObjectRequest> _pendingGetObjectByRequestId = new();
    private readonly ConcurrentDictionary<long, PendingAcknowledgeRequest> _pendingAcknowledgeByRequestId = new();

    public StoreProtocolHandler(IProtocolHandlerContext clientContext)
    {
        _clientContext = clientContext ?? throw new ArgumentNullException(nameof(clientContext));
    }

    public async Task<DataObject> GetObjectAsync(string uri, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(uri))
        {
            throw new ArgumentException("Resource URI is required.", nameof(uri));
        }

        var requestMessageId = _clientContext.ReserveMessageId();
        var pendingRequest = new PendingGetObjectRequest();
        if (!_pendingGetObjectByRequestId.TryAdd(requestMessageId, pendingRequest))
        {
            throw new InvalidOperationException("Failed to register pending GetObject request.");
        }

        using var cancellationRegistration = cancellationToken.Register(() => pendingRequest.Completion.TrySetCanceled(cancellationToken));

        try
        {
            var request = new GetObject { uri = uri };

            await _clientContext.SendEtpMessageAsync(ProtocolId, GetObjectMessageType, request, cancellationToken, messageId: requestMessageId);

            var timeoutTask = Task.Delay(TimeSpan.FromSeconds(30));
            var completedTask = await Task.WhenAny(pendingRequest.Completion.Task, timeoutTask);
            if (completedTask == timeoutTask)
            {
                pendingRequest.Completion.TrySetException(new TimeoutException("Timed out waiting for GetObject response."));
            }

            return await pendingRequest.Completion.Task;
        }
        finally
        {
            _pendingGetObjectByRequestId.TryRemove(requestMessageId, out _);
        }
    }

    public async Task<WitsmlLog> GetLogHeaderAsync(string uri, CancellationToken cancellationToken)
    {
        var dataObject = await GetObjectAsync(uri, cancellationToken);
        if (dataObject?.data == null || dataObject.data.Length == 0)
        {
            throw new InvalidOperationException("Store.GetObject returned an empty payload.");
        }

        using var payloadStream = new MemoryStream(dataObject.data, writable: false);
        using var decodedStream = CreateDecodedPayloadStream(payloadStream, dataObject.contentEncoding);
        using var reader = XmlReader.Create(decodedStream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            IgnoreComments = true,
            IgnoreWhitespace = true,
            XmlResolver = null
        });

        var log = ReadLogHeader(reader);
        return log ?? throw new InvalidOperationException($"Store.GetObject did not return a log header for '{uri}'.");
    }

    public async Task<T> GetObjectAsWitsmlAsync<T>(string uri, CancellationToken cancellationToken) where T : IWitsmlQueryType, new()
    {
        var dataObject = await GetObjectAsync(uri, cancellationToken);
        if (dataObject?.data == null || dataObject.data.Length == 0)
        {
            throw new InvalidOperationException("Store.GetObject returned an empty payload.");
        }

        var xmlBytes = GetDecodedPayloadBytes(dataObject.data, dataObject.contentEncoding);
        var xml = Encoding.UTF8.GetString(xmlBytes);

        return XmlHelper.Deserialize(xml, new T());
    }

    public async Task<IWitsmlObjectList> GetObjectAsWitsmlAsync(string uri, CancellationToken cancellationToken)
    {
        var dataObject = await GetObjectAsync(uri, cancellationToken);
        if (dataObject?.data == null || dataObject.data.Length == 0)
        {
            throw new InvalidOperationException("Store.GetObject returned an empty payload.");
        }

        var xmlBytes = GetDecodedPayloadBytes(dataObject.data, dataObject.contentEncoding);
        var xml = Encoding.UTF8.GetString(xmlBytes);

        var template = ToObjectList(dataObject.resource?.contentType);
        return XmlHelper.Deserialize(xml, template);
    }

    private static IWitsmlObjectList ToObjectList(string contentType)
    {
        var objectType = ExtractObjectTypeFromContentType(contentType);

        return objectType.ToLowerInvariant() switch
        {
            "log" => new WitsmlLogs(),
            "mudlog" => new WitsmlMudLogs(),
            "trajectory" => new WitsmlTrajectories(),
            "attachment" => new WitsmlAttachments(),
            "bharun" => new WitsmlBhaRuns(),
            "fluidsreport" => new WitsmlFluidsReports(),
            "formationmarker" => new WitsmlFormationMarkers(),
            "message" => new WitsmlMessages(),
            "rig" => new WitsmlRigs(),
            "risk" => new WitsmlRisks(),
            "tubular" => new WitsmlTubulars(),
            "wbgeometry" => new WitsmlWbGeometrys(),
            "dataworkorder" => new WitsmlDataWorkOrders(),
            _ => throw new InvalidOperationException($"No IWitsmlObjectList mapping for contentType type '{objectType}'.")
        };
    }

    private static string ExtractObjectTypeFromContentType(string contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            throw new InvalidOperationException("Store.GetObject contentType is missing.");
        }

        var match = ContentTypeTypeRegex.Match(contentType);
        if (!match.Success)
        {
            throw new InvalidOperationException($"Could not infer WITSML object type from contentType '{contentType}'. Missing 'type='.");
        }

        var objectType = match.Groups["type"].Value.Trim();
        return objectType;
    }

    public Task PutObjectAsWitsmlAsync<T>(string uri, string contentType, T witsmlObject, CancellationToken cancellationToken) where T : IWitsmlQueryType
    {
        if (string.IsNullOrWhiteSpace(uri))
        {
            throw new ArgumentException("Resource URI is required.", nameof(uri));
        }

        if (string.IsNullOrWhiteSpace(contentType))
        {
            throw new ArgumentException("Content type is required.", nameof(contentType));
        }

        ArgumentNullException.ThrowIfNull(witsmlObject);

        var xml = XmlHelper.Serialize(witsmlObject);
        var data = Encoding.UTF8.GetBytes(xml);

        string name = null;
        if (witsmlObject is IWitsmlObjectList list)
        {
            name = list.Objects?.FirstOrDefault()?.Name;
        }
        else if (witsmlObject is WitsmlWells wells)
        {
            name = wells.Wells?.FirstOrDefault()?.Name;
        }
        else if (witsmlObject is WitsmlWellbores wellbores)
        {
            name = wellbores.Wellbores?.FirstOrDefault()?.Name;
        }

        var dataObject = new DataObject
        {
            resource = new Resource
            {
                uri = uri,
                contentType = contentType,
                name = name,
                resourceType = "DataObject",
                customData = new Dictionary<string, string>(),
                lastChanged = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            },
            contentEncoding = string.Empty,
            data = data
        };

        return PutObjectAsync(dataObject, cancellationToken);
    }

    public async Task PutObjectAsync(DataObject dataObject, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dataObject);

        var requestMessageId = _clientContext.ReserveMessageId();
        var pendingRequest = new PendingAcknowledgeRequest();
        if (!_pendingAcknowledgeByRequestId.TryAdd(requestMessageId, pendingRequest))
        {
            throw new InvalidOperationException("Failed to register pending PutObject request.");
        }

        using var cancellationRegistration = cancellationToken.Register(() => pendingRequest.Completion.TrySetCanceled(cancellationToken));

        try
        {
            var request = new PutObject { dataObject = dataObject };
            await _clientContext.SendEtpMessageAsync(ProtocolId, PutObjectMessageType, request, cancellationToken, messageId: requestMessageId);

            var timeoutTask = Task.Delay(TimeSpan.FromSeconds(30));
            var completedTask = await Task.WhenAny(pendingRequest.Completion.Task, timeoutTask);
            if (completedTask == timeoutTask)
            {
                pendingRequest.Completion.TrySetException(new TimeoutException("Timed out waiting for PutObject acknowledge."));
            }

            await pendingRequest.Completion.Task;
        }
        finally
        {
            _pendingAcknowledgeByRequestId.TryRemove(requestMessageId, out _);
        }
    }

    public async Task DeleteObjectAsync(string uri, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(uri))
        {
            throw new ArgumentException("Resource URI is required.", nameof(uri));
        }

        var requestMessageId = _clientContext.ReserveMessageId();
        var pendingRequest = new PendingAcknowledgeRequest();
        if (!_pendingAcknowledgeByRequestId.TryAdd(requestMessageId, pendingRequest))
        {
            throw new InvalidOperationException("Failed to register pending DeleteObject request.");
        }

        using var cancellationRegistration = cancellationToken.Register(() => pendingRequest.Completion.TrySetCanceled(cancellationToken));

        try
        {
            var request = new DeleteObject { uri = uri };
            await _clientContext.SendEtpMessageAsync(ProtocolId, DeleteObjectMessageType, request, cancellationToken, messageId: requestMessageId);

            var timeoutTask = Task.Delay(TimeSpan.FromSeconds(30));
            var completedTask = await Task.WhenAny(pendingRequest.Completion.Task, timeoutTask);
            if (completedTask == timeoutTask)
            {
                pendingRequest.Completion.TrySetException(new TimeoutException("Timed out waiting for DeleteObject acknowledge."));
            }

            await pendingRequest.Completion.Task;
        }
        finally
        {
            _pendingAcknowledgeByRequestId.TryRemove(requestMessageId, out _);
        }
    }

    private static byte[] GetDecodedPayloadBytes(byte[] payload, string contentEncoding)
    {
        if (string.IsNullOrWhiteSpace(contentEncoding))
        {
            return payload;
        }

        if (!string.Equals(contentEncoding, "gzip", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Unsupported contentEncoding '{contentEncoding}' for Store.GetObject payload.");
        }

        using var compressedStream = new MemoryStream(payload);
        using var gzipStream = new GZipStream(compressedStream, CompressionMode.Decompress);
        using var outputStream = new MemoryStream();
        gzipStream.CopyTo(outputStream);
        return outputStream.ToArray();
    }

    private static Stream CreateDecodedPayloadStream(Stream payload, string contentEncoding)
    {
        if (string.IsNullOrWhiteSpace(contentEncoding))
        {
            return payload;
        }

        if (string.Equals(contentEncoding, "gzip", StringComparison.OrdinalIgnoreCase))
        {
            return new GZipStream(payload, CompressionMode.Decompress);
        }

        throw new InvalidOperationException($"Unsupported contentEncoding '{contentEncoding}' for Store.GetObject payload.");
    }

    private static WitsmlLog ReadLogHeader(XmlReader reader)
    {
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "log")
            {
                continue;
            }

            using var logReader = reader.ReadSubtree();
            logReader.Read();
            var log = new WitsmlLog
            {
                Uid = logReader.GetAttribute("uid"),
                UidWell = logReader.GetAttribute("uidWell"),
                UidWellbore = logReader.GetAttribute("uidWellbore")
            };
            ReadLogHeaderFields(logReader, log);
            return log;
        }

        return null;
    }

    private static void ReadLogHeaderFields(XmlReader reader, WitsmlLog log)
    {
        var curveInfoCount = 0;
        var readNext = true;
        while (!reader.EOF)
        {
            if (readNext && !reader.Read())
            {
                break;
            }

            readNext = true;
            if (reader.NodeType != XmlNodeType.Element || reader.Depth != 1)
            {
                continue;
            }

            switch (reader.LocalName)
            {
                case "nameWell":
                    log.NameWell = reader.ReadElementContentAsString();
                    readNext = false;
                    break;
                case "nameWellbore":
                    log.NameWellbore = reader.ReadElementContentAsString();
                    readNext = false;
                    break;
                case "name":
                    log.Name = reader.ReadElementContentAsString();
                    readNext = false;
                    break;
                case "objectGrowing":
                    log.ObjectGrowing = reader.ReadElementContentAsString();
                    readNext = false;
                    break;
                case "serviceCompany":
                    log.ServiceCompany = reader.ReadElementContentAsString();
                    readNext = false;
                    break;
                case "runNumber":
                    log.RunNumber = reader.ReadElementContentAsString();
                    readNext = false;
                    break;
                case "indexType":
                    log.IndexType = reader.ReadElementContentAsString();
                    readNext = false;
                    break;
                case "startIndex":
                    log.StartIndex = ReadIndex(reader);
                    readNext = false;
                    break;
                case "endIndex":
                    log.EndIndex = ReadIndex(reader);
                    readNext = false;
                    break;
                case "startDateTimeIndex":
                    log.StartDateTimeIndex = reader.ReadElementContentAsString();
                    readNext = false;
                    break;
                case "endDateTimeIndex":
                    log.EndDateTimeIndex = reader.ReadElementContentAsString();
                    readNext = false;
                    break;
                case "direction":
                    log.Direction = reader.ReadElementContentAsString();
                    readNext = false;
                    break;
                case "indexCurve":
                    log.IndexCurve = new WitsmlIndexCurve { Value = reader.ReadElementContentAsString() };
                    readNext = false;
                    break;
                case "commonData":
                    log.CommonData = ReadCommonData(reader);
                    break;
                case "logCurveInfo":
                    curveInfoCount++;
                    reader.Skip();
                    readNext = false;
                    break;
                default:
                    reader.Skip();
                    readNext = false;
                    break;
            }
        }

        log.LogCurveInfoCount = curveInfoCount;
    }

    private static WitsmlIndex ReadIndex(XmlReader reader)
    {
        var uom = reader.GetAttribute("uom");
        var value = reader.ReadElementContentAsString();
        return new WitsmlIndex(value) { Uom = uom ?? string.Empty };
    }

    private static WitsmlCommonData ReadCommonData(XmlReader reader)
    {
        using var commonDataReader = reader.ReadSubtree();
        commonDataReader.Read();
        var commonData = new WitsmlCommonData();
        var readNext = true;
        while (!commonDataReader.EOF)
        {
            if (readNext && !commonDataReader.Read())
            {
                break;
            }

            readNext = true;
            if (commonDataReader.NodeType != XmlNodeType.Element || commonDataReader.Depth != 1)
            {
                continue;
            }

            switch (commonDataReader.LocalName)
            {
                case "dTimCreation":
                    commonData.DTimCreation = commonDataReader.ReadElementContentAsString();
                    readNext = false;
                    break;
                case "dTimLastChange":
                    commonData.DTimLastChange = commonDataReader.ReadElementContentAsString();
                    readNext = false;
                    break;
                default:
                    commonDataReader.Skip();
                    readNext = false;
                    break;
            }
        }

        return commonData;
    }

    public void TryHandle(MessageHeader header, BinaryDecoder decoder)
    {
        ArgumentNullException.ThrowIfNull(header);
        var correlationId = header.correlationId;

        if (_pendingGetObjectByRequestId.TryGetValue(correlationId, out var getObjectRequest))
        {
            HandleGetObjectResponse(header, decoder, getObjectRequest, _clientContext);
            return;
        }

        if (_pendingAcknowledgeByRequestId.TryGetValue(correlationId, out var ackRequest))
        {
            HandleAcknowledgeResponse(header, decoder, ackRequest, _clientContext);
        }
    }

    private static void HandleGetObjectResponse(MessageHeader header, BinaryDecoder decoder, PendingGetObjectRequest pendingRequest, IProtocolHandlerContext clientContext)
    {
        var messageType = header.messageType;
        var messageFlags = header.messageFlags;

        if (EtpMessageHelpers.TryReadProtocolException(messageType, decoder, "Store.GetObject", out var protocolException, out var protocolExceptionBody))
        {
            clientContext.LogReceivedMessage(header, protocolExceptionBody);
            pendingRequest.Completion.TrySetException(protocolException);
            return;
        }

        if (messageType == EtpMessageHelpers.AcknowledgeMessageType && EtpMessageHelpers.HasMessageFlag(messageFlags, EtpMessageHelpers.NoDataMessageFlag))
        {
            pendingRequest.Completion.TrySetException(new InvalidOperationException("No data was returned for Store.GetObject."));
            return;
        }

        if (messageType != GetObjectResponseMessageType)
        {
            return;
        }

        var responseReader = new SpecificReader<Energistics.Protocol.Store.Object>(Energistics.Protocol.Store.Object._SCHEMA, Energistics.Protocol.Store.Object._SCHEMA);
        var response = responseReader.Read(new Energistics.Protocol.Store.Object(), decoder);
        clientContext.LogReceivedMessage(header, response);
        if (response?.dataObject != null)
        {
            lock (pendingRequest)
            {
                pendingRequest.Object = MergeDataObjectParts(pendingRequest.Object, response.dataObject);
            }
        }

        var isMultiPart = EtpMessageHelpers.HasMessageFlag(messageFlags, EtpMessageHelpers.MultiPartMessageFlag);
        var isFinalMessagePart = !isMultiPart || EtpMessageHelpers.HasMessageFlag(messageFlags, EtpMessageHelpers.FinalPartMessageFlag);
        if (!isFinalMessagePart)
        {
            return;
        }

        DataObject result;
        lock (pendingRequest)
        {
            result = pendingRequest.Object;
        }

        if (result == null)
        {
            pendingRequest.Completion.TrySetException(new InvalidOperationException("Store.GetObject completed without a data object payload."));
            return;
        }

        pendingRequest.Completion.TrySetResult(result);
    }

    private static void HandleAcknowledgeResponse(MessageHeader header, BinaryDecoder decoder, PendingAcknowledgeRequest pendingRequest, IProtocolHandlerContext clientContext)
    {
        var messageType = header.messageType;

        if (EtpMessageHelpers.TryReadProtocolException(messageType, decoder, "Store", out var protocolException, out var protocolExceptionBody))
        {
            clientContext.LogReceivedMessage(header, protocolExceptionBody);
            pendingRequest.Completion.TrySetException(protocolException);
            return;
        }

        if (messageType == EtpMessageHelpers.AcknowledgeMessageType)
        {
            var ackReader = new SpecificReader<Acknowledge>(Acknowledge._SCHEMA, Acknowledge._SCHEMA);
            var acknowledge = ackReader.Read(new Acknowledge(), decoder);
            clientContext.LogReceivedMessage(header, acknowledge);
            pendingRequest.Completion.TrySetResult();
        }
    }

    private static DataObject MergeDataObjectParts(DataObject current, DataObject incoming)
    {
        if (current == null)
        {
            return incoming;
        }

        if (incoming == null)
        {
            return current;
        }

        if (incoming.resource != null)
        {
            current.resource = incoming.resource;
        }

        if (!string.IsNullOrWhiteSpace(incoming.contentEncoding))
        {
            current.contentEncoding = incoming.contentEncoding;
        }

        if (incoming.data == null || incoming.data.Length == 0)
        {
            return current;
        }

        if (current.data == null || current.data.Length == 0)
        {
            current.data = incoming.data;
            return current;
        }

        var combined = new byte[current.data.Length + incoming.data.Length];
        Buffer.BlockCopy(current.data, 0, combined, 0, current.data.Length);
        Buffer.BlockCopy(incoming.data, 0, combined, current.data.Length, incoming.data.Length);
        current.data = combined;

        return current;
    }

    private sealed class PendingGetObjectRequest
    {
        public TaskCompletionSource<DataObject> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DataObject Object { get; set; }
    }

    private sealed class PendingAcknowledgeRequest
    {
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
