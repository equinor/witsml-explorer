using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

using Energistics.Datatypes.ChannelData;

using Witsml.ETP;

namespace WitsmlExplorer.Api.Services.ETP
{
    internal sealed class EtpLogStreamState
    {
        private const string DefaultStreamId = "default-stream";
        private readonly object _syncRoot = new();
        private readonly Dictionary<EtpLogStreamKey, EtpLogStreamStateSnapshot> _statesByStreamId = new();

        private static EtpLogStreamKey CreateKey(SessionKey sessionKey, string streamId)
        {
            return new EtpLogStreamKey(sessionKey, NormalizeStreamId(streamId));
        }

        private static string NormalizeStreamId(string streamId)
        {
            return string.IsNullOrWhiteSpace(streamId) ? DefaultStreamId : streamId;
        }

        public static string CreateScopedStreamId(SessionKey sessionKey, string streamId)
        {
            string value = string.Join(
                "\0",
                sessionKey.UserId,
                sessionKey.Username,
                sessionKey.ServerUri?.AbsoluteUri,
                NormalizeStreamId(streamId));
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
            return Convert.ToHexString(hash);
        }

        public void Set(
            SessionKey sessionKey,
            string streamId,
            string scopedStreamId,
            Dictionary<long, ChannelMetadataRecord> channelRecordsById,
            Dictionary<long, string> channelMnemonicById,
            string indexCurveMnemonic,
            string indexUom,
            string direction,
            bool isTimeBased,
            IEtpClient client)
        {
            var key = CreateKey(sessionKey, streamId);
            lock (_syncRoot)
            {
                _statesByStreamId[key] = new EtpLogStreamStateSnapshot(
                    new Dictionary<long, ChannelMetadataRecord>(channelRecordsById),
                    new Dictionary<long, string>(channelMnemonicById),
                    indexCurveMnemonic,
                    indexUom,
                    direction,
                    isTimeBased,
                    scopedStreamId,
                    client);
            }
        }

        public EtpLogStreamStateSnapshot GetSnapshot(SessionKey sessionKey, string streamId)
        {
            var key = CreateKey(sessionKey, streamId);
            lock (_syncRoot)
            {
                return _statesByStreamId.TryGetValue(key, out var snapshot)
                    ? snapshot
                    : new EtpLogStreamStateSnapshot(
                        new Dictionary<long, ChannelMetadataRecord>(),
                        new Dictionary<long, string>(),
                        null,
                        null,
                        null,
                        false,
                        null,
                        null);
            }
        }

        public void Clear(SessionKey sessionKey, string streamId)
        {
            var key = CreateKey(sessionKey, streamId);
            lock (_syncRoot)
            {
                _statesByStreamId.Remove(key);
            }
        }

        public IList<EtpLogStreamStateSnapshot> RemoveByUserId(string userId)
        {
            lock (_syncRoot)
            {
                var matchingKeys = new List<EtpLogStreamKey>();
                var matchingStates = new List<EtpLogStreamStateSnapshot>();
                foreach (var entry in _statesByStreamId)
                {
                    if (string.Equals(entry.Key.SessionKey.UserId, userId, StringComparison.Ordinal))
                    {
                        matchingKeys.Add(entry.Key);
                        matchingStates.Add(entry.Value);
                    }
                }

                foreach (var key in matchingKeys)
                {
                    _statesByStreamId.Remove(key);
                }

                return matchingStates;
            }
        }
    }

    internal readonly record struct EtpLogStreamKey(SessionKey SessionKey, string StreamId);

    internal sealed class EtpLogStreamStateSnapshot
    {
        public EtpLogStreamStateSnapshot(
            Dictionary<long, ChannelMetadataRecord> channelRecordsById,
            Dictionary<long, string> channelMnemonicById,
            string indexCurveMnemonic,
            string indexUom,
            string direction,
            bool isTimeBased,
            string scopedStreamId,
            IEtpClient client)
        {
            ChannelRecordsById = channelRecordsById;
            ChannelMnemonicById = channelMnemonicById;
            IndexCurveMnemonic = indexCurveMnemonic;
            IndexUom = indexUom;
            Direction = direction;
            IsTimeBased = isTimeBased;
            ScopedStreamId = scopedStreamId;
            Client = client;
        }

        public Dictionary<long, ChannelMetadataRecord> ChannelRecordsById { get; }
        public Dictionary<long, string> ChannelMnemonicById { get; }
        public string IndexCurveMnemonic { get; }
        public string IndexUom { get; }
        public string Direction { get; }
        public bool IsTimeBased { get; }
        public string ScopedStreamId { get; }
        public IEtpClient Client { get; }
    }
}
