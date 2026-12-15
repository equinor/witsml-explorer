using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Energistics.Datatypes.ChannelData;
using Energistics.Protocol.ChannelStreaming;

using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

using Witsml;
using Witsml.Data;
using Witsml.Data.Curves;

using WitsmlExplorer.Api.Models;

namespace WitsmlExplorer.Api.Services.ETP
{
    public interface IEtpLogService
    {
        Task<LogObject> GetLog(string wellUid, string wellboreUid, string logUid, CancellationToken? cancellationToken);
        Task<ICollection<LogObject>> GetLogs(string wellUid, string wellboreUid, CancellationToken? cancellationToken);
        Task<ICollection<LogCurveInfo>> GetLogCurveInfo(string wellUid, string wellboreUid, string logUid, CancellationToken? cancellationToken);
        Task<LogData> ReadLogData(string wellUid, string wellboreUid, string logUid, List<string> mnemonics, bool startIndexIsInclusive, string start, string end, bool loadAllData, bool stream, string streamId, CancellationToken? cancellationToken);
        Task<bool> StartStream(string streamId, string wellUid, string wellboreUid, string logUid, List<string> mnemonics, string start, CancellationToken? cancellationToken);
        Task<LogData> ReadStreamedData(string streamId, CancellationToken? cancellationToken);
        Task<bool> StopStream(string streamId, CancellationToken? cancellationToken);
        Task ClearStreamsForUser(string userId, CancellationToken cancellationToken);
    }

    public class EtpLogService : EtpService, IEtpLogService
    {
        const int MaxRows = 10_000;
        private const int MaxConcurrentLogHeaderRequests = 4;
        private const int MaxLogMetadataCacheEntries = 10_000;
        private static readonly TimeSpan LogMetadataCacheTimeToLive = TimeSpan.FromSeconds(10);
        private static readonly ConcurrentDictionary<LogMetadataCacheKey, CachedLogMetadata> LogMetadataCache = new();
        private readonly IChannelMetadataMemoryCache _channelMetadataMemoryCache;
        private readonly ILogger<EtpLogService> _logger;
        private static readonly EtpLogStreamState _streamState = new();

        public EtpLogService(IEtpClientProvider etpClientProvider, IChannelMetadataMemoryCache channelMetadataMemoryCache, ILogger<EtpLogService> logger) : base(etpClientProvider)
        {
            _channelMetadataMemoryCache = channelMetadataMemoryCache;
            _logger = logger;
        }

        public async Task<LogObject> GetLog(string wellUid, string wellboreUid, string logUid, CancellationToken? cancellationToken)
        {
            var client = await GetEtpClient(cancellationToken);
            var uri = EtpUriHelper.CreateObjectUri(wellUid, wellboreUid, EntityType.Log, logUid);
            var objList = await client.GetObjectAsWitsmlAsync<WitsmlLogs>(uri, cancellationToken ?? CancellationToken.None);
            if (objList == null || !objList.Objects.Any())
            {
                return null;
            }

            return LogObject.FromWitsml(objList.Logs.FirstOrDefault());
        }

        public async Task<ICollection<LogObject>> GetLogs(string wellUid, string wellboreUid, CancellationToken? cancellationToken)
        {
            var ct = cancellationToken ?? CancellationToken.None;
            var context = await GetEtpClientContext(ct);
            var client = context.Client;
            var uri = EtpUriHelper.CreateObjectUri(wellUid, wellboreUid, EntityType.Log);
            var resources = await client.GetResourcesAsync(uri, ct);
            var logs = new LogObject[resources.Count];

            await Parallel.ForEachAsync(
                Enumerable.Range(0, resources.Count),
                new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = MaxConcurrentLogHeaderRequests },
                async (index, token) =>
                {
                    var resource = resources[index];
                    if (string.IsNullOrWhiteSpace(resource?.uri))
                    {
                        throw new InvalidOperationException("ETP Discovery returned a log resource without a URI.");
                    }

                    var cacheKey = new LogMetadataCacheKey(context.SessionKey, resource.uri);
                    if (TryGetCachedLogMetadata(cacheKey, resource.lastChanged, out var cachedLog))
                    {
                        logs[index] = cachedLog;
                        return;
                    }

                    var logHeader = await client.GetLogHeaderAsync(resource.uri, token);
                    if (string.IsNullOrWhiteSpace(logHeader?.IndexType))
                    {
                        throw new InvalidOperationException($"ETP log '{resource.uri}' did not return log header/index metadata.");
                    }

                    var log = LogObject.FromWitsml(logHeader);
                    logs[index] = log;
                    CacheLogMetadata(cacheKey, resource.lastChanged, log);
                });

            return logs.OrderBy(log => log.Name).ToList();
        }

        private static bool TryGetCachedLogMetadata(LogMetadataCacheKey key, long lastChanged, out LogObject log)
        {
            log = null;
            if (!LogMetadataCache.TryGetValue(key, out var cached) ||
                cached.LastChanged != lastChanged ||
                cached.ExpiresAt <= DateTimeOffset.UtcNow)
            {
                return false;
            }

            log = cached.Log;
            return true;
        }

        private static void CacheLogMetadata(LogMetadataCacheKey key, long lastChanged, LogObject log)
        {
            LogMetadataCache[key] = new CachedLogMetadata(lastChanged, DateTimeOffset.UtcNow + LogMetadataCacheTimeToLive, log);
            var excessEntries = LogMetadataCache.Count - MaxLogMetadataCacheEntries;
            if (excessEntries <= 0)
            {
                return;
            }

            foreach (var keyToRemove in LogMetadataCache.Keys.Take(excessEntries))
            {
                LogMetadataCache.TryRemove(keyToRemove, out _);
            }
        }

        private readonly record struct LogMetadataCacheKey(SessionKey SessionKey, string Uri);

        private sealed record CachedLogMetadata(long LastChanged, DateTimeOffset ExpiresAt, LogObject Log);

        public async Task<LogData> ReadLogData(string wellUid, string wellboreUid, string logUid, List<string> mnemonics,
            bool startIndexIsInclusive, string start, string end, bool loadAllData, bool stream, string streamId, CancellationToken? cancellationToken)
        {
            if (stream)
            {
                var context = await GetEtpClientContext(cancellationToken);
                var streamState = _streamState.GetSnapshot(context.SessionKey, streamId);
                var isStreamingStarted = streamState.ChannelMnemonicById.Count > 0 &&
                                         !string.IsNullOrWhiteSpace(streamState.IndexCurveMnemonic);

                if (isStreamingStarted)
                {
                    return await ReadStreamedData(streamId, cancellationToken);
                }

                var started = await StartStream(streamId, wellUid, wellboreUid, logUid, mnemonics, start, cancellationToken);
                if (!started)
                {
                    return new LogData();
                }

                return await ReadStreamedData(streamId, cancellationToken);
            }

            var ct = cancellationToken ?? CancellationToken.None;
            var client = await GetEtpClient(ct);

            var emls = new List<string>(mnemonics.Count);
            for (int i = 0; i < mnemonics.Count; i++)
            {
                emls.Add(EtpUriHelper.CreateChannelUri(wellUid, wellboreUid, logUid, mnemonics[i]));
            }

            _channelMetadataMemoryCache.ResetIfContextChanged(wellUid, wellboreUid, logUid);

            var channelLookup = new Dictionary<long, ChannelMetadata>();
            var missingEmls = new List<string>(emls.Count);

            foreach (var eml in emls)
            {
                if (_channelMetadataMemoryCache.TryGet(eml, out var cachedChannel))
                {
                    channelLookup[cachedChannel.channelId] = CreateSingleChannelMetadata(cachedChannel);
                }
                else
                {
                    missingEmls.Add(eml);
                }
            }

            if (missingEmls.Count > 0)
            {
                var fetchedChannelLookup = await client.GetChannelMetadataAsync(missingEmls, ct);
                if (fetchedChannelLookup != null)
                {
                    foreach (var metadata in fetchedChannelLookup.Values)
                    {
                        if (metadata?.channels == null)
                        {
                            continue;
                        }

                        foreach (var channel in metadata.channels)
                        {
                            if (string.IsNullOrWhiteSpace(channel?.channelUri))
                            {
                                continue;
                            }

                            _channelMetadataMemoryCache.Set(channel);
                            channelLookup[channel.channelId] = CreateSingleChannelMetadata(channel);
                        }
                    }
                }
            }

            if (channelLookup.Count == 0)
                return new LogData();

            var firstChannel = channelLookup.Values
                                .SelectMany(m => m.channels ?? Enumerable.Empty<Energistics.Datatypes.ChannelData.ChannelMetadataRecord>())
                                .FirstOrDefault();

            if (firstChannel?.indexes == null || firstChannel.indexes.Count == 0)
                return new LogData();

            var indexMetadata = firstChannel.indexes[0];
            bool isTimeBased = indexMetadata.indexType == Energistics.Datatypes.ChannelData.ChannelIndexTypes.Time;
            var indexCurveMnemonic = !string.IsNullOrWhiteSpace(indexMetadata.mnemonic)
                ? indexMetadata.mnemonic
                : (isTimeBased ? "time" : "depth");

            string indexUom = firstChannel.indexes[0].uom ?? "unitless";

            long startIndex = long.MinValue;
            long endIndex = long.MaxValue;

            if (isTimeBased)
            {
                if (DateTimeOffset.TryParse(start, out var startDt))
                    startIndex = startDt.ToUnixTimeMilliseconds() * 1000;

                if (DateTimeOffset.TryParse(end, out var endDt))
                    endIndex = endDt.ToUnixTimeMilliseconds() * 1000;
            }
            else
            {
                if (double.TryParse(start, CultureInfo.InvariantCulture, out var s))
                    startIndex = (long)(s * 1000);

                if (double.TryParse(end, CultureInfo.InvariantCulture, out var e))
                    endIndex = (long)(e * 1000);
            }

            var channelIds = new List<long>(channelLookup.Count);
            var channelRecords = new Dictionary<long, Energistics.Datatypes.ChannelData.ChannelMetadataRecord>(channelLookup.Count);
            var emlToMnemonic = new Dictionary<string, string>(emls.Count);

            for (int i = 0; i < emls.Count; i++)
                emlToMnemonic[emls[i]] = mnemonics[i];

            // Flatten + deduplicate in ONE PASS (avoid GroupBy)
            foreach (var metadata in channelLookup.Values)
            {
                if (metadata?.channels == null) continue;

                foreach (var ch in metadata.channels)
                {
                    if (!channelRecords.ContainsKey(ch.channelId))
                    {
                        channelRecords[ch.channelId] = ch;
                        channelIds.Add(ch.channelId);
                    }
                }
            }


            var channelMnemonicById = new Dictionary<long, string>(channelRecords.Count);
            foreach (var kvp in channelRecords)
            {
                var ch = kvp.Value;

                if (!string.IsNullOrEmpty(ch.channelUri) &&
                    emlToMnemonic.TryGetValue(ch.channelUri, out var mnemonic))
                {
                    channelMnemonicById[kvp.Key] = mnemonic;
                }
                else
                {
                    channelMnemonicById[kvp.Key] = ch.channelName;
                }
            }

            var channelData = await client.GetChannelRangeDataAsync(channelIds, startIndex, endIndex, MaxRows, ct);

            var dataByIndex = new Dictionary<long, Dictionary<string, LogDataValue>>();

            foreach (var response in channelData)
            {
                if (response?.data == null) continue;

                foreach (var item in response.data)
                {
                    if (item?.indexes == null || item.indexes.Count == 0)
                        continue;

                    if (!channelMnemonicById.TryGetValue(item.channelId, out var mnemonic))
                        continue;

                    var indexValue = item.indexes[0];

                    if (!dataByIndex.TryGetValue(indexValue, out var row))
                    {
                        row = new Dictionary<string, LogDataValue>(8); // small initial capacity
                        dataByIndex[indexValue] = row;
                    }

                    if (item.value?.item != null)
                    {
                        row[mnemonic] = new LogDataValue(Convert.ToString(item.value.item, CultureInfo.InvariantCulture));
                    }

                    if (!row.ContainsKey(indexCurveMnemonic))
                    {
                        var formattedIndexValue = isTimeBased
                            ? DateTimeOffset.FromUnixTimeMilliseconds(indexValue / 1000).ToString("O")
                            : (indexValue / 1000d).ToString(CultureInfo.InvariantCulture);

                        row[indexCurveMnemonic] = new LogDataValue(formattedIndexValue);
                    }
                }
            }


            var direction = firstChannel.indexes[0].direction.ToString();

            List<long> keys = [..dataByIndex.Keys];

            if (string.Equals(direction, "Decreasing", StringComparison.OrdinalIgnoreCase))
            {
                keys.Sort((a, b) => b.CompareTo(a)); // reverse sort faster
            }
            else
            {
                keys.Sort();
            }


            int limit = Math.Min(keys.Count, MaxRows);

            List<Dictionary<string, LogDataValue>> dataRows = new(limit);
            long? first = null;
            for (int i = 0; i < limit; i++)
            {
                var k = keys[i];
                var data = dataByIndex[k];
                dataRows.Add(data);
                first ??= k;
            }

            long? last = null;
            if (limit > 0)
            {
                last = keys[limit - 1];
            }


            var mnemonicLookup = channelRecords.Values.Where(x => !string.IsNullOrWhiteSpace(x.channelName)).ToDictionary(x => x.channelName, x => x.uom);

            List<CurveSpecification> curveSpecifications = new(channelMnemonicById.Count + 1);

            curveSpecifications.Add(new CurveSpecification
            {
                Mnemonic = indexCurveMnemonic,
                Unit = indexUom
            });

            foreach (var kv in channelMnemonicById)
            {
                string mnemonic = kv.Value;
                if (string.Equals(mnemonic, indexCurveMnemonic, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string uom;

                // Use TryGetValue to avoid exceptions if key is missing
                mnemonicLookup.TryGetValue(mnemonic, out uom);
                uom ??= "";

                curveSpecifications.Add(new CurveSpecification
                {
                    Mnemonic = mnemonic,
                    Unit = uom
                });
            }


            return new LogData
            {
                StartIndex = first.HasValue ? FormatEtpIndex(first.Value) : start,
                EndIndex = last.HasValue ? FormatEtpIndex(last.Value) : end,
                Direction = direction,
                CurveSpecifications = curveSpecifications,
                Data = dataRows
            };
        }

        private static string FormatEtpIndex(long index)
        {
            var dateTime = DateTimeOffset.UnixEpoch.AddTicks(index * 10);
            return dateTime.ToString("O", CultureInfo.InvariantCulture);
        }

        private static ChannelMetadata CreateSingleChannelMetadata(ChannelMetadataRecord channelMetadataRecord)
        {
            return new ChannelMetadata
            {
                channels = new List<ChannelMetadataRecord> { channelMetadataRecord }
            };
        }

        public async Task<ICollection<LogCurveInfo>> GetLogCurveInfo(string wellUid, string wellboreUid, string logUid, CancellationToken? cancellationToken)
        {
            var client = await GetEtpClient(cancellationToken);
            var uri = EtpUriHelper.CreateObjectUri(wellUid, wellboreUid, EntityType.Log, logUid);
            var objList = await client.GetObjectAsWitsmlAsync<WitsmlLogs>(uri, cancellationToken ?? CancellationToken.None);
            var witsmlLog = objList?.Logs?.FirstOrDefault();
            return witsmlLog?.LogCurveInfo.Select(LogObject.LogCurveInfoFromWitsml).ToList();
        }

        public async Task<bool> StartStream(string streamId, string wellUid, string wellboreUid, string logUid, List<string> mnemonics, string start, CancellationToken? cancellationToken)
        {
            var ct = cancellationToken ?? CancellationToken.None;
            var context = await GetEtpClientContext(ct);
            var client = context.Client;

            var emls = new List<string>(mnemonics.Count);
            for (int i = 0; i < mnemonics.Count; i++)
            {
                emls.Add(EtpUriHelper.CreateChannelUri(wellUid, wellboreUid, logUid, mnemonics[i]));
            }

            _channelMetadataMemoryCache.ResetIfContextChanged(wellUid, wellboreUid, logUid);

            var channelLookup = new Dictionary<long, ChannelMetadata>();
            var missingEmls = new List<string>(emls.Count);

            foreach (var eml in emls)
            {
                if (_channelMetadataMemoryCache.TryGet(eml, out var cachedChannel))
                {
                    channelLookup[cachedChannel.channelId] = CreateSingleChannelMetadata(cachedChannel);
                }
                else
                {
                    missingEmls.Add(eml);
                }
            }

            if (missingEmls.Count > 0)
            {
                var fetchedChannelLookup = await client.GetChannelMetadataAsync(missingEmls, ct);
                if (fetchedChannelLookup != null)
                {
                    foreach (var metadata in fetchedChannelLookup.Values)
                    {
                        if (metadata?.channels == null)
                        {
                            continue;
                        }

                        foreach (var channel in metadata.channels)
                        {
                            if (string.IsNullOrWhiteSpace(channel?.channelUri))
                            {
                                continue;
                            }

                            _channelMetadataMemoryCache.Set(channel);
                            channelLookup[channel.channelId] = CreateSingleChannelMetadata(channel);
                        }
                    }
                }
            }

            if (channelLookup.Count == 0)
                return false;

            var firstChannel = channelLookup.Values
                                .SelectMany(m => m.channels ?? Enumerable.Empty<Energistics.Datatypes.ChannelData.ChannelMetadataRecord>())
                                .FirstOrDefault();

            if (firstChannel?.indexes == null || firstChannel.indexes.Count == 0)
                return false;

            var indexMetadata = firstChannel.indexes[0];
            bool isTimeBased = indexMetadata.indexType == Energistics.Datatypes.ChannelData.ChannelIndexTypes.Time;
            var indexCurveMnemonic = !string.IsNullOrWhiteSpace(indexMetadata.mnemonic)
                ? indexMetadata.mnemonic
                : (isTimeBased ? "time" : "depth");

            string indexUom = firstChannel.indexes[0].uom ?? "unitless";

            long? streamStartIndex = null;
            if (isTimeBased)
            {
                if (DateTimeOffset.TryParse(start, out var startDateTimeOffset))
                {
                    streamStartIndex = startDateTimeOffset.ToUnixTimeMilliseconds() * 1000;
                }
            }
            else if (double.TryParse(start, NumberStyles.Float, CultureInfo.InvariantCulture, out var startDepth))
            {
                streamStartIndex = (long)(startDepth * 1000);
            }

            var channelIds = new List<long>(channelLookup.Count);
            var channelRecords = new Dictionary<long, Energistics.Datatypes.ChannelData.ChannelMetadataRecord>(channelLookup.Count);
            var emlToMnemonic = new Dictionary<string, string>(emls.Count);

            for (int i = 0; i < emls.Count; i++)
                emlToMnemonic[emls[i]] = mnemonics[i];

            // Flatten + deduplicate in ONE PASS (avoid GroupBy)
            foreach (var metadata in channelLookup.Values)
            {
                if (metadata?.channels == null) continue;

                foreach (var ch in metadata.channels)
                {
                    if (!channelRecords.ContainsKey(ch.channelId))
                    {
                        channelRecords[ch.channelId] = ch;
                        channelIds.Add(ch.channelId);
                    }
                }
            }


            var channelMnemonicById = new Dictionary<long, string>(channelRecords.Count);
            foreach (var kvp in channelRecords)
            {
                var ch = kvp.Value;

                if (!string.IsNullOrEmpty(ch.channelUri) &&
                    emlToMnemonic.TryGetValue(ch.channelUri, out var mnemonic))
                {
                    channelMnemonicById[kvp.Key] = mnemonic;
                }
                else
                {
                    channelMnemonicById[kvp.Key] = ch.channelName;
                }
            }

            if (streamId != "")
            {
                var scopedStreamId = EtpLogStreamState.CreateScopedStreamId(context.SessionKey, streamId);
                await client.StartStreamAsync(scopedStreamId, channelIds, streamStartIndex, ct);

                _streamState.Set(
                    context.SessionKey,
                    streamId,
                    scopedStreamId,
                    channelRecords,
                    channelMnemonicById,
                    indexCurveMnemonic,
                    indexUom,
                    firstChannel.indexes[0].direction.ToString(),
                    isTimeBased,
                    client);
            }

            return true;

        }

        public async Task<bool> StopStream(string streamId, CancellationToken? cancellationToken)
        {
            var ct = cancellationToken ?? CancellationToken.None;
            var context = await GetEtpClientContext(ct);
            var streamState = _streamState.GetSnapshot(context.SessionKey, streamId);
            var client = streamState.Client;
            if (client == null)
            {
                return true;
            }

            try
            {
                await client.StopStreamAsync(streamState.ScopedStreamId, ct);
                return true;
            }
            finally
            {
                _streamState.Clear(context.SessionKey, streamId);
            }
        }

        public async Task<LogData> ReadStreamedData(string streamId, CancellationToken? cancellationToken)
        {
            var ct = cancellationToken ?? CancellationToken.None;
            var context = await GetEtpClientContext(ct);
            var streamState = _streamState.GetSnapshot(context.SessionKey, streamId);
            var client = streamState.Client ?? throw new InvalidOperationException("StartStream must be called before ReadStreamedData.");
            var channelData = await client.ReadStreamedDataAsync(streamState.ScopedStreamId, ct);

            var channelMnemonicById = streamState.ChannelMnemonicById;
            var channelRecordsById = streamState.ChannelRecordsById;
            var indexCurveMnemonic = streamState.IndexCurveMnemonic;
            var indexUom = streamState.IndexUom;
            var direction = streamState.Direction;
            var isTimeBased = streamState.IsTimeBased;

            if (channelMnemonicById.Count == 0 || string.IsNullOrWhiteSpace(indexCurveMnemonic))
            {
                return new LogData
                {
                    StartIndex = string.Empty,
                    EndIndex = string.Empty,
                    Direction = direction ?? string.Empty,
                    CurveSpecifications = [],
                    Data = []
                };
            }

            var dataByIndex = new Dictionary<long, Dictionary<string, LogDataValue>>();

            foreach (var response in channelData)
            {
                if (response?.data == null)
                {
                    continue;
                }

                foreach (var item in response.data)
                {
                    if (item?.indexes == null || item.indexes.Count == 0)
                    {
                        continue;
                    }

                    if (!channelMnemonicById.TryGetValue(item.channelId, out var mnemonic))
                    {
                        continue;
                    }

                    var indexValue = item.indexes[0];
                    if (!dataByIndex.TryGetValue(indexValue, out var row))
                    {
                        row = new Dictionary<string, LogDataValue>(8);
                        dataByIndex[indexValue] = row;
                    }

                    if (item.value?.item != null)
                    {
                        row[mnemonic] = new LogDataValue(Convert.ToString(item.value.item, CultureInfo.InvariantCulture));
                    }

                    if (!row.ContainsKey(indexCurveMnemonic))
                    {
                        var formattedIndexValue = isTimeBased
                            ? DateTimeOffset.FromUnixTimeMilliseconds(indexValue / 1000).ToString("O")
                            : (indexValue / 1000d).ToString(CultureInfo.InvariantCulture);

                        row[indexCurveMnemonic] = new LogDataValue(formattedIndexValue);
                    }
                }
            }

            if (dataByIndex.Count == 0)
            {
                var emptyCurveSpecifications = BuildCurveSpecifications(channelMnemonicById, channelRecordsById, indexCurveMnemonic, indexUom);
                return new LogData
                {
                    StartIndex = string.Empty,
                    EndIndex = string.Empty,
                    Direction = direction ?? string.Empty,
                    CurveSpecifications = emptyCurveSpecifications,
                    Data = []
                };
            }

            List<long> keys = [..dataByIndex.Keys];
            if (string.Equals(direction, "Decreasing", StringComparison.OrdinalIgnoreCase))
            {
                keys.Sort((a, b) => b.CompareTo(a));
            }
            else
            {
                keys.Sort();
            }

            int limit = Math.Min(keys.Count, MaxRows);
            List<Dictionary<string, LogDataValue>> dataRows = new(limit);
            long? first = null;
            for (int i = 0; i < limit; i++)
            {
                var key = keys[i];
                dataRows.Add(dataByIndex[key]);
                first ??= key;
            }

            var last = keys[limit - 1];
            var curveSpecifications = BuildCurveSpecifications(channelMnemonicById, channelRecordsById, indexCurveMnemonic, indexUom);

            return new LogData
            {
                StartIndex = first.HasValue ? FormatEtpIndex(first.Value) : string.Empty,
                EndIndex = FormatEtpIndex(last),
                Direction = direction ?? string.Empty,
                CurveSpecifications = curveSpecifications,
                Data = dataRows
            };
        }

        public async Task ClearStreamsForUser(string userId, CancellationToken cancellationToken)
        {
            foreach (var streamState in _streamState.RemoveByUserId(userId))
            {
                try
                {
                    await streamState.Client.StopStreamAsync(
                        streamState.ScopedStreamId,
                        cancellationToken);
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception,
                        "Failed to stop an ETP stream while clearing streams for a logged-out user.");
                }
            }
        }

        private static List<CurveSpecification> BuildCurveSpecifications(
            Dictionary<long, string> channelMnemonicById,
            Dictionary<long, ChannelMetadataRecord> channelRecordsById,
            string indexCurveMnemonic,
            string indexUom)
        {
            var mnemonicLookup = channelRecordsById.Values
                .Where(x => !string.IsNullOrWhiteSpace(x.channelName))
                .GroupBy(x => x.channelName)
                .ToDictionary(g => g.Key, g => g.First().uom);

            List<CurveSpecification> curveSpecifications = new(channelMnemonicById.Count + 1)
            {
                new CurveSpecification
                {
                    Mnemonic = indexCurveMnemonic,
                    Unit = indexUom ?? string.Empty
                }
            };

            foreach (var kv in channelMnemonicById)
            {
                var mnemonic = kv.Value;
                if (string.Equals(mnemonic, indexCurveMnemonic, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                mnemonicLookup.TryGetValue(mnemonic, out var uom);
                curveSpecifications.Add(new CurveSpecification
                {
                    Mnemonic = mnemonic,
                    Unit = uom ?? string.Empty
                });
            }

            return curveSpecifications;
        }


    }
}
