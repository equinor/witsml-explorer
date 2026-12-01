using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

using WitsmlExplorer.Api.Services;

using Xunit;

namespace WitsmlExplorer.Api.Tests.Services
{
    public sealed class LogUploadServiceTests : IDisposable
    {
        private const string Owner = "owner";
        private readonly string _directory;
        private readonly LogUploadService _service;

        public LogUploadServiceTests()
        {
            _directory = Path.Combine(Path.GetTempPath(), "witsml-explorer-upload-tests", Guid.NewGuid().ToString("N"));
            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["LogUpload:TempDirectory"] = _directory,
                    ["LogUpload:MaxFileSizeBytes"] = "100"
                })
                .Build();
            _service = new LogUploadService(configuration, NullLogger<LogUploadService>.Instance);
        }

        public void Dispose()
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, true);
            }
        }

        private static MemoryStream ToStream(string value) => new(Encoding.UTF8.GetBytes(value));

        [Fact]
        public async Task AppendChunk_AllChunks_FileCanBeRead()
        {
            LogUploadInfo upload = _service.CreateUpload(Owner, "test.las", 10);

            await _service.AppendChunk(upload.UploadId, Owner, 0, ToStream("01234"), CancellationToken.None);
            LogUploadInfo result = await _service.AppendChunk(upload.UploadId, Owner, 5, ToStream("56789"), CancellationToken.None);

            Assert.True(result.IsComplete);
            using StreamReader reader = new(_service.OpenRead(upload.UploadId, Owner));
            Assert.Equal("0123456789", reader.ReadToEnd());
        }

        [Fact]
        public async Task AppendChunk_WrongOffset_ReturnsConflict()
        {
            LogUploadInfo upload = _service.CreateUpload(Owner, "test.las", 10);
            await _service.AppendChunk(upload.UploadId, Owner, 0, ToStream("01234"), CancellationToken.None);

            LogUploadException ex = await Assert.ThrowsAsync<LogUploadException>(() =>
                _service.AppendChunk(upload.UploadId, Owner, 0, ToStream("01234"), CancellationToken.None));

            Assert.Equal(409, ex.StatusCode);
        }

        [Fact]
        public async Task AppendChunk_ExceedsTotalSize_IsRejectedAndTruncated()
        {
            LogUploadInfo upload = _service.CreateUpload(Owner, "test.las", 4);

            LogUploadException ex = await Assert.ThrowsAsync<LogUploadException>(() =>
                _service.AppendChunk(upload.UploadId, Owner, 0, ToStream("01234"), CancellationToken.None));

            Assert.Equal(413, ex.StatusCode);
            Assert.Equal(0, _service.GetUpload(upload.UploadId, Owner).ReceivedBytes);
        }

        [Fact]
        public async Task DeleteUpload_WaitsForAppend_AndQueuedAppendSharesLock()
        {
            LogUploadInfo upload = _service.CreateUpload(Owner, "test.las", 2);
            using BlockingReadStream content = new("a");
            Task<LogUploadInfo> appendTask = _service.AppendChunk(upload.UploadId, Owner, 0, content, CancellationToken.None);
            await content.ReadStarted.WaitAsync(TimeSpan.FromSeconds(5));

            using ManualResetEventSlim deleteStarted = new();
            Task deleteTask = Task.Run(() =>
            {
                deleteStarted.Set();
                _service.DeleteUpload(upload.UploadId, Owner);
            });
            Assert.True(deleteStarted.Wait(TimeSpan.FromSeconds(5)));
            Task<LogUploadInfo> queuedAppendTask = _service.AppendChunk(upload.UploadId, Owner, 1, ToStream("b"), CancellationToken.None);

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100));
                Assert.False(deleteTask.IsCompleted);
                Assert.False(queuedAppendTask.IsCompleted);
                Assert.True(File.Exists(GetUploadPath(upload.UploadId, ".data")));
                Assert.True(File.Exists(GetUploadPath(upload.UploadId, ".json")));
            }
            finally
            {
                content.ReleaseRead();
            }

            await appendTask;
            Exception queuedAppendException = await Record.ExceptionAsync(async () => await queuedAppendTask);
            if (queuedAppendException != null)
            {
                LogUploadException uploadException = Assert.IsType<LogUploadException>(queuedAppendException);
                Assert.Equal(404, uploadException.StatusCode);
            }
            await deleteTask;

            Assert.Empty(Directory.GetFiles(_directory));
        }

        [Fact]
        public async Task DeleteExpiredUploads_WaitsForAppend_AndRechecksExpiration()
        {
            LogUploadInfo upload = _service.CreateUpload(Owner, "test.las", 10);
            string metadataPath = GetUploadPath(upload.UploadId, ".json");
            File.SetLastWriteTimeUtc(metadataPath, DateTime.UtcNow - TimeSpan.FromDays(2));

            using BlockingReadStream content = new("a");
            Task<LogUploadInfo> appendTask = _service.AppendChunk(upload.UploadId, Owner, 0, content, CancellationToken.None);
            await content.ReadStarted.WaitAsync(TimeSpan.FromSeconds(5));

            using ManualResetEventSlim cleanupStarted = new();
            Task cleanupTask = Task.Run(() =>
            {
                cleanupStarted.Set();
                _service.DeleteExpiredUploads(TimeSpan.FromHours(1));
            });
            Assert.True(cleanupStarted.Wait(TimeSpan.FromSeconds(5)));

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100));
                Assert.False(cleanupTask.IsCompleted);
                Assert.True(File.Exists(GetUploadPath(upload.UploadId, ".data")));
                Assert.True(File.Exists(metadataPath));
            }
            finally
            {
                content.ReleaseRead();
            }

            await appendTask;
            await cleanupTask;

            Assert.True(File.Exists(GetUploadPath(upload.UploadId, ".data")));
            Assert.True(File.Exists(metadataPath));
            Assert.Equal(1, _service.GetUpload(upload.UploadId, Owner).ReceivedBytes);
        }

        [Fact]
        public void GetUpload_OtherOwner_ReturnsNotFound()
        {
            LogUploadInfo upload = _service.CreateUpload(Owner, "test.las", 10);

            LogUploadException ex = Assert.Throws<LogUploadException>(() => _service.GetUpload(upload.UploadId, "other"));

            Assert.Equal(404, ex.StatusCode);
        }

        [Theory]
        [InlineData("..\\..\\secret")]
        [InlineData("not-a-guid")]
        public void GetUpload_InvalidId_ReturnsBadRequest(string uploadId)
        {
            LogUploadException ex = Assert.Throws<LogUploadException>(() => _service.GetUpload(uploadId, Owner));

            Assert.Equal(400, ex.StatusCode);
        }

        [Fact]
        public void CreateUpload_TooLarge_ReturnsBadRequest()
        {
            LogUploadException ex = Assert.Throws<LogUploadException>(() => _service.CreateUpload(Owner, "test.las", 101));

            Assert.Equal(400, ex.StatusCode);
        }

        [Fact]
        public void OpenRead_IncompleteUpload_Throws()
        {
            LogUploadInfo upload = _service.CreateUpload(Owner, "test.las", 10);

            Assert.Throws<LogUploadException>(() => _service.OpenRead(upload.UploadId, Owner));
        }

        [Fact]
        public void DeleteUpload_RemovesFiles()
        {
            LogUploadInfo upload = _service.CreateUpload(Owner, "test.las", 10);

            _service.DeleteUpload(upload.UploadId, Owner);

            Assert.Empty(Directory.GetFiles(_directory));
        }

        private string GetUploadPath(string uploadId, string extension) => Path.Combine(_directory, uploadId + extension);

        private sealed class BlockingReadStream : Stream
        {
            private readonly byte[] _content;
            private readonly TaskCompletionSource<bool> _readStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> _continueReading = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private bool _hasRead;

            public BlockingReadStream(string content)
            {
                _content = Encoding.UTF8.GetBytes(content);
            }

            public Task ReadStarted => _readStarted.Task;

            public void ReleaseRead() => _continueReading.TrySetResult(true);

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush() => throw new NotSupportedException();
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                _readStarted.TrySetResult(true);
                await _continueReading.Task.WaitAsync(cancellationToken);
                if (_hasRead)
                {
                    return 0;
                }

                _hasRead = true;
                _content.AsMemory().CopyTo(buffer);
                return _content.Length;
            }
        }
    }
}
