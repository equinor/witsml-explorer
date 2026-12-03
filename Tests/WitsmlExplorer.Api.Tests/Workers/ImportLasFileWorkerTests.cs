using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging;

using Moq;

using Serilog;

using Witsml;
using Witsml.Data;
using Witsml.ServiceReference;

using WitsmlExplorer.Api.Jobs;
using WitsmlExplorer.Api.Jobs.Common;
using WitsmlExplorer.Api.Models;
using WitsmlExplorer.Api.Services;
using WitsmlExplorer.Api.Workers;

using Xunit;

namespace WitsmlExplorer.Api.Tests.Workers
{
    public class ImportLasFileWorkerTests
    {
        private const string WellUid = "wellUid";
        private const string WellboreUid = "wellboreUid";
        private const string LogUid = "logUid";
        private const string UploadId = "0123456789abcdef0123456789abcdef";
        private const string LasContent = @"~V
 VERS. 2.0 :
 WRAP. NO :
~W
 NULL. -999.25 :
~C
 DEPT.M :
 GR  .GAPI :
 GR  .API :
~A
100.0 1 -999.25
100.5 2 3
";

        private readonly Mock<IWitsmlClient> _witsmlClient;
        private readonly Mock<ILogUploadService> _uploadService;
        private readonly ImportLasFileWorker _worker;

        public ImportLasFileWorkerTests()
        {
            Mock<IWitsmlClientProvider> witsmlClientProvider = new();
            _witsmlClient = new Mock<IWitsmlClient>();
            witsmlClientProvider.Setup(provider => provider.GetClient()).Returns(_witsmlClient.Object);
            LogUtils.SetUpGetServerCapabilites(_witsmlClient);
            ILoggerFactory loggerFactory = new LoggerFactory();
            loggerFactory.AddSerilog(Log.Logger);
            _uploadService = new Mock<ILogUploadService>();
            _worker = new ImportLasFileWorker(loggerFactory.CreateLogger<ImportLasFileJob>(), witsmlClientProvider.Object, _uploadService.Object, configuration: null);
        }

        [Fact]
        public void GetImportColumns_RenamesIndexAndDuplicates()
        {
            List<LasCurve> curves = new()
            {
                new LasCurve { Mnemonic = "DEPT", Unit = "M" },
                new LasCurve { Mnemonic = "GR", Unit = "GAPI" },
                new LasCurve { Mnemonic = "GR", Unit = "API" }
            };

            List<ImportLasFileWorker.ImportColumn> columns = ImportLasFileWorker.GetImportColumns(curves, "Depth", null);

            Assert.Equal(new[] { "Depth", "GR", "GR(2)" }, columns.Select(c => c.Mnemonic));
            Assert.Equal(new[] { 0, 1, 2 }, columns.Select(c => c.SourceIndex));
        }

        [Fact]
        public void GetImportColumns_FiltersSelectedMnemonics()
        {
            List<LasCurve> curves = new()
            {
                new LasCurve { Mnemonic = "GR", Unit = "API" },
                new LasCurve { Mnemonic = "DEPT", Unit = "M" },
                new LasCurve { Mnemonic = "RES", Unit = "OHMM" }
            };

            List<ImportLasFileWorker.ImportColumn> columns = ImportLasFileWorker.GetImportColumns(curves, "DEPT", new[] { "RES" });

            Assert.Equal(new[] { "DEPT", "RES" }, columns.Select(c => c.Mnemonic));
            Assert.Equal(new[] { 1, 2 }, columns.Select(c => c.SourceIndex));
        }

        [Theory]
        [InlineData("12:30:15/01-Feb-2024", "HH:mm:ss/dd-MMM-yyyy", "2024-02-01T12:30:15.000Z")]
        [InlineData("03/04/2024 01:00 PM", "dd/MM/yyyy hh:mm a", "2024-04-03T13:00:00.000Z")]
        [InlineData("2024-02-01T12:30:15.123Z", "yyyy-MM-dd'T'HH:mm:ss.SSSX", "2024-02-01T12:30:15.123Z")]
        [InlineData("2024-02-01T12:30:15.123+02:00", "yyyy-MM-dd'T'HH:mm:ss.SSSX", "2024-02-01T10:30:15.123Z")]
        [InlineData("2024-02-01T12:30:15Z", "", "2024-02-01T12:30:15.000Z")]
        public void ConvertDateTime_ReturnsIsoString(string value, string format, string expected)
        {
            Assert.Equal(expected, ImportLasFileWorker.ConvertDateTime(value, format));
        }

        [Fact]
        public void ConvertDateTime_ExplicitFormatMismatch_ThrowsWithoutFallback()
        {
            InvalidDataException exception = Assert.Throws<InvalidDataException>(() =>
                ImportLasFileWorker.ConvertDateTime("03/04/2024 01:00 PM", "dd/MM/yyyy hh:mm"));

            Assert.Contains("03/04/2024 01:00 PM", exception.Message);
            Assert.Contains("dd/MM/yyyy hh:mm", exception.Message);
        }

        [Theory]
        [InlineData("31/04/2024", "dd/MM/yyyy")]
        [InlineData("2024-02-01", "YYYY-MM-dd")]
        public void ConvertDateTime_InvalidOrUnsupportedFormat_Throws(string value, string format)
        {
            Assert.Throws<InvalidDataException>(() => ImportLasFileWorker.ConvertDateTime(value, format));
        }

        [Theory]
        [InlineData("31/12/99", "dd/MM/yy")]
        [InlineData("03/04/31", "dd/MM/yy")]
        [InlineData("3/4/9", "d/M/y")]
        [InlineData("03/04/031", "dd/MM/yyy")]
        public void ConvertDateTime_ShortYearToken_ThrowsAmbiguousYear(string value, string format)
        {
            InvalidDataException exception = Assert.Throws<InvalidDataException>(() => ImportLasFileWorker.ConvertDateTime(value, format));

            Assert.Contains("yyyy", exception.Message);
            Assert.Contains(format, exception.Message);
        }

        [Fact]
        public void ConvertDateTime_QuotedShortYearLiteral_IsAllowed()
        {
            Assert.Equal("2024-04-03T00:00:00.000Z", ImportLasFileWorker.ConvertDateTime("yy 03/04/2024", "'yy' dd/MM/yyyy"));
        }

        [Fact]
        public async Task Execute_TwoDigitYearFormat_FailsBeforeAnyUpdate()
        {
            const string timeLasContent = @"~V
 VERS. 2.0 :
 WRAP. NO :
~C
 DEPT.
 GR  .GAPI :
~A
31/12/99 1
";
            SetUpUpload(timeLasContent);
            SetUpLogHeader(new List<WitsmlLogCurveInfo>
            {
                new() { Mnemonic = "Depth", Unit = CommonConstants.Unit.Unitless },
                new() { Mnemonic = "GR", Unit = "GAPI" }
            }, WitsmlLog.WITSML_INDEX_TYPE_DATE_TIME);
            ImportLasFileJob job = CreateJob() with { DateTimeFormat = "dd/MM/yy" };

            (WorkerResult result, RefreshAction _) = await _worker.Execute(job);

            Assert.False(result.IsSuccess);
            Assert.Contains("dd/MM/yy", result.Reason);
            _witsmlClient.Verify(client => client.UpdateInStoreAsync(It.IsAny<WitsmlLogs>()), Times.Never);
        }

        [Fact]
        public async Task Execute_DateTimeFormatMismatch_FailsBeforeAnyUpdate()
        {
            const string timeLasContent = @"~V
 VERS. 2.0 :
 WRAP. NO :
~C
 DEPT.
 GR  .GAPI :
~A
""03/04/2024 01:00 PM"" 1
";
            SetUpUpload(timeLasContent);
            SetUpLogHeader(new List<WitsmlLogCurveInfo>
            {
                new() { Mnemonic = "Depth", Unit = CommonConstants.Unit.Unitless },
                new() { Mnemonic = "GR", Unit = "GAPI" }
            }, WitsmlLog.WITSML_INDEX_TYPE_DATE_TIME);
            ImportLasFileJob job = CreateJob() with { DateTimeFormat = "dd/MM/yyyy hh:mm" };

            (WorkerResult result, RefreshAction refresh) = await _worker.Execute(job);

            Assert.False(result.IsSuccess);
            Assert.Contains("dd/MM/yyyy hh:mm", result.Reason);
            Assert.Null(refresh);
            _witsmlClient.Verify(client => client.UpdateInStoreAsync(It.IsAny<WitsmlLogs>()), Times.Never);
        }

        [Fact]
        public async Task Execute_ParseFailsAfterMnemonicsAdded_ReturnsLogRefresh()
        {
            const string timeLasContent = @"~V
 VERS. 2.0 :
 WRAP. NO :
~C
 DEPT.
 GR  .GAPI :
 GR2 .API :
~A
""03/04/2024 01:00 PM"" 1 2
";
            SetUpUpload(timeLasContent);
            SetUpLogHeader(new List<WitsmlLogCurveInfo>
            {
                new() { Mnemonic = "Depth", Unit = CommonConstants.Unit.Unitless },
                new() { Mnemonic = "GR", Unit = "GAPI" }
            }, WitsmlLog.WITSML_INDEX_TYPE_DATE_TIME);
            _witsmlClient.Setup(client => client.UpdateInStoreAsync(It.IsAny<WitsmlLogs>()))
                .ReturnsAsync(new QueryResult(true));
            ImportLasFileJob job = CreateJob() with { DateTimeFormat = "dd/MM/yyyy hh:mm" };

            (WorkerResult result, RefreshAction refresh) = await _worker.Execute(job);

            Assert.False(result.IsSuccess);
            Assert.Contains("partially updating the log", result.Message);
            RefreshObjects refreshObjects = Assert.IsType<RefreshObjects>(refresh);
            Assert.Equal(EntityType.Log, refreshObjects.EntityType);
            _witsmlClient.Verify(client => client.UpdateInStoreAsync(It.IsAny<WitsmlLogs>()), Times.Once);
            _uploadService.Verify(s => s.DeleteUpload(UploadId, It.IsAny<string>()), Times.Once);
        }

        [Fact]
        public async Task Execute_BatchFailsAfterMnemonicsAdded_ReturnsLogRefresh()
        {
            SetUpUpload();
            SetUpLogHeader();
            int calls = 0;
            _witsmlClient.Setup(client => client.UpdateInStoreAsync(It.IsAny<WitsmlLogs>()))
                .ReturnsAsync(() => ++calls == 1 ? new QueryResult(true) : new QueryResult(false, "error"));

            (WorkerResult result, RefreshAction refresh) = await _worker.Execute(CreateJob());

            Assert.False(result.IsSuccess);
            Assert.IsType<RefreshObjects>(refresh);
            _uploadService.Verify(s => s.DeleteUpload(UploadId, It.IsAny<string>()), Times.Once);
        }

        [Theory]
        [InlineData("m", "m")]
        [InlineData(" M ", "m")]
        [InlineData("m", "M")]
        [InlineData("FT", "ft")]
        [InlineData("ft", "FT")]
        [InlineData("GAPI", "GAPI")]
        [InlineData("", "unitless")]
        [InlineData(null, "unitless")]
        [InlineData("unitless", null)]
        public void GetUnitList_EquivalentUnits_PreservesHeaderUnit(string sourceUnit, string headerUnit)
        {
            WitsmlLog log = new()
            {
                LogCurveInfo = new List<WitsmlLogCurveInfo> { new() { Mnemonic = "Curve", Unit = headerUnit } }
            };
            List<ImportLasFileWorker.ImportColumn> columns = new() { new(0, "Curve", sourceUnit) };

            string units = ImportLasFileWorker.GetUnitList(log, columns);

            Assert.Equal(headerUnit ?? CommonConstants.Unit.Unitless, units);
        }

        [Theory]
        [InlineData("Depth", "M", "ft")]
        [InlineData("GR", "GAPI", "m")]
        [InlineData("GR", "Pa", "pA")]
        [InlineData("GR", "", "m")]
        [InlineData("Depth", "M", null)]
        [InlineData("Depth", "M", "")]
        public async Task Execute_UnitMismatch_RejectsBeforeAnyUpdate(string mnemonic, string sourceUnit, string headerUnit)
        {
            SetUpUpload(LasContent.Replace("DEPT.M", $"DEPT.{(mnemonic == "Depth" ? sourceUnit : "M")}")
                .Replace("GR  .GAPI", $"GR  .{(mnemonic == "GR" ? sourceUnit : "GAPI")}"));
            SetUpLogHeader(new List<WitsmlLogCurveInfo>
            {
                new() { Mnemonic = "Depth", Unit = mnemonic == "Depth" ? headerUnit : "m" },
                new() { Mnemonic = "GR", Unit = mnemonic == "GR" ? headerUnit : "GAPI" }
            });

            (WorkerResult result, RefreshAction refresh) = await _worker.Execute(CreateJob());

            Assert.False(result.IsSuccess);
            Assert.Contains($"mnemonic '{mnemonic}'", result.Reason);
            Assert.Contains($"LAS unit '{(string.IsNullOrWhiteSpace(sourceUnit) ? "unitless" : sourceUnit)}'", result.Reason);
            Assert.Contains($"log header unit '{(string.IsNullOrWhiteSpace(headerUnit) ? "unitless" : headerUnit)}'", result.Reason);
            Assert.Null(refresh);
            _witsmlClient.Verify(client => client.UpdateInStoreAsync(It.IsAny<WitsmlLogs>()), Times.Never);
            _uploadService.Verify(s => s.DeleteUpload(UploadId, It.IsAny<string>()), Times.Once);
        }

        [Fact]
        public async Task Execute_UnselectedUnitMismatch_ImportsSelectedCurves()
        {
            SetUpUpload();
            SetUpLogHeader(new List<WitsmlLogCurveInfo>
            {
                new() { Mnemonic = "Depth", Unit = "m" },
                new() { Mnemonic = "GR", Unit = "m" }
            });
            ImportLasFileJob job = CreateJob() with { Mnemonics = new[] { "GR(2)" } };
            List<WitsmlLogs> updates = new();
            _witsmlClient.Setup(client => client.UpdateInStoreAsync(It.IsAny<WitsmlLogs>()))
                .Callback<WitsmlLogs>(updates.Add)
                .ReturnsAsync(new QueryResult(true));

            (WorkerResult result, RefreshAction _) = await _worker.Execute(job);

            Assert.True(result.IsSuccess);
            WitsmlLogData data = updates.Last().Logs.First().LogData;
            Assert.Equal("Depth,GR(2)", data.MnemonicList);
            Assert.Equal("m,API", data.UnitList);
            Assert.Equal(new[] { "100.0,", "100.5,3" }, data.Data.Select(d => d.Data));
        }

        [Theory]
        [InlineData(" GAPI ", "GAPI")]
        [InlineData("", "unitless")]
        [InlineData(null, "unitless")]
        public void GetUnitList_NewCurve_NormalizesLasUnit(string sourceUnit, string expected)
        {
            List<ImportLasFileWorker.ImportColumn> columns = new() { new(0, "NewCurve", sourceUnit) };

            Assert.Equal(expected, ImportLasFileWorker.GetUnitList(new WitsmlLog(), columns));
        }

        [Fact]
        public async Task Execute_ImportsRowsAndDeletesUpload()
        {
            SetUpUpload();
            SetUpLogHeader();
            List<WitsmlLogs> updates = new();
            _witsmlClient.Setup(client => client.UpdateInStoreAsync(It.IsAny<WitsmlLogs>()))
                .Callback<WitsmlLogs>(updates.Add)
                .ReturnsAsync(new QueryResult(true));

            (WorkerResult result, RefreshAction _) = await _worker.Execute(CreateJob());

            Assert.True(result.IsSuccess);
            WitsmlLogData data = updates.Last().Logs.First().LogData;
            Assert.Equal("Depth,GR,GR(2)", data.MnemonicList);
            Assert.Equal("m,GAPI,API", data.UnitList);
            Assert.Equal(new[] { "100.0,1,", "100.5,2,3" }, data.Data.Select(d => d.Data));
            _uploadService.Verify(s => s.DeleteUpload(UploadId, It.IsAny<string>()), Times.Once);
        }

        [Fact]
        public async Task Execute_UpdateFails_ReturnsFailureAndDeletesUpload()
        {
            SetUpUpload();
            SetUpLogHeader();
            _witsmlClient.Setup(client => client.UpdateInStoreAsync(It.IsAny<WitsmlLogs>()))
                .ReturnsAsync(new QueryResult(false, "error"));

            (WorkerResult result, RefreshAction refresh) = await _worker.Execute(CreateJob());

            Assert.False(result.IsSuccess);
            Assert.Null(refresh);
            _uploadService.Verify(s => s.DeleteUpload(UploadId, It.IsAny<string>()), Times.Once);
        }

        [Fact]
        public async Task Execute_CancelledBeforeStart_DoesNotUpdateLog()
        {
            using CancellationTokenSource cancellation = new();
            cancellation.Cancel();

            (WorkerResult result, RefreshAction refresh) = await _worker.Execute(CreateJob(), cancellation.Token);

            Assert.False(result.IsSuccess);
            Assert.Null(refresh);
            _witsmlClient.Verify(client => client.UpdateInStoreAsync(It.IsAny<WitsmlLogs>()), Times.Never);
            _uploadService.Verify(s => s.DeleteUpload(UploadId, It.IsAny<string>()), Times.Once);
        }

        [Fact]
        public async Task ExecuteJob_CancelledImport_IsCancelableAndMarkedCancelled()
        {
            ImportLasFileJob job = CreateJob();
            job.JobInfo = new JobInfo { TargetServer = "http://server" };
            using CancellationTokenSource cancellation = new();
            cancellation.Cancel();

            (WorkerResult result, _) = await _worker.ExecuteJob(job, cancellation.Token);

            Assert.True(job.JobInfo.IsCancelable);
            Assert.False(result.IsSuccess);
            Assert.Equal(JobStatus.Cancelled, job.JobInfo.Status);
        }

        [Fact]
        public async Task Execute_CancelledAfterAddingCurves_RefreshesWithoutWritingRows()
        {
            SetUpUpload();
            SetUpLogHeader();
            using CancellationTokenSource cancellation = new();
            _witsmlClient.Setup(client => client.UpdateInStoreAsync(It.IsAny<WitsmlLogs>()))
                .Callback(() => cancellation.Cancel())
                .ReturnsAsync(new QueryResult(true));

            (WorkerResult result, RefreshAction refresh) = await _worker.Execute(CreateJob(), cancellation.Token);

            Assert.False(result.IsSuccess);
            Assert.IsType<RefreshObjects>(refresh);
            _witsmlClient.Verify(client => client.UpdateInStoreAsync(It.IsAny<WitsmlLogs>()), Times.Once);
            _uploadService.Verify(s => s.DeleteUpload(UploadId, It.IsAny<string>()), Times.Once);
        }

        [Fact]
        public async Task Execute_CancelledDuringDataWrite_ReportsWrittenRowsAndRefreshes()
        {
            SetUpUpload();
            SetUpLogHeader(new List<WitsmlLogCurveInfo>
            {
                new() { Mnemonic = "Depth", Unit = "m" },
                new() { Mnemonic = "GR", Unit = "GAPI" },
                new() { Mnemonic = "GR(2)", Unit = "API" }
            });
            using CancellationTokenSource cancellation = new();
            _witsmlClient.Setup(client => client.UpdateInStoreAsync(It.IsAny<WitsmlLogs>()))
                .Callback(() => cancellation.Cancel())
                .ReturnsAsync(new QueryResult(true));

            (WorkerResult result, RefreshAction refresh) = await _worker.Execute(CreateJob(), cancellation.Token);

            Assert.False(result.IsSuccess);
            Assert.Contains("2 rows", result.Reason);
            Assert.IsType<RefreshObjects>(refresh);
            _witsmlClient.Verify(client => client.UpdateInStoreAsync(It.IsAny<WitsmlLogs>()), Times.Once);
            _uploadService.Verify(s => s.DeleteUpload(UploadId, It.IsAny<string>()), Times.Once);
        }

        [Fact]
        public async Task Execute_CancelledBetweenSplitRequests_StopsAndRefreshesWrittenRows()
        {
            SetUpUpload();
            SetUpLogHeader(new List<WitsmlLogCurveInfo>
            {
                new() { Mnemonic = "Depth", Unit = "m" },
                new() { Mnemonic = "GR", Unit = "GAPI" },
                new() { Mnemonic = "GR(2)", Unit = "API" }
            });
            using CancellationTokenSource cancellation = new();
            int calls = 0;
            _witsmlClient.Setup(client => client.UpdateInStoreAsync(It.IsAny<WitsmlLogs>()))
                .ReturnsAsync(() =>
                {
                    if (++calls == 1)
                    {
                        throw new System.ServiceModel.CommunicationException("Request Entity Too Large");
                    }
                    cancellation.Cancel();
                    return new QueryResult(true);
                });

            (WorkerResult result, RefreshAction refresh) = await _worker.Execute(CreateJob(), cancellation.Token);

            Assert.False(result.IsSuccess);
            Assert.Contains("1 rows", result.Reason);
            Assert.IsType<RefreshObjects>(refresh);
            _witsmlClient.Verify(client => client.UpdateInStoreAsync(It.IsAny<WitsmlLogs>()), Times.Exactly(2));
            _uploadService.Verify(s => s.DeleteUpload(UploadId, It.IsAny<string>()), Times.Once);
        }

        private void SetUpUpload(string content = LasContent)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(content);
            _uploadService.Setup(s => s.GetUpload(UploadId, It.IsAny<string>()))
                .Returns(new LogUploadInfo { UploadId = UploadId, FileName = "test.las", TotalSize = bytes.Length, ReceivedBytes = bytes.Length });
            _uploadService.Setup(s => s.OpenRead(UploadId, It.IsAny<string>())).Returns(() => new MemoryStream(bytes));
        }

        private void SetUpLogHeader(List<WitsmlLogCurveInfo> curves = null, string indexType = WitsmlLog.WITSML_INDEX_TYPE_MD)
        {
            WitsmlLogs log = new()
            {
                Logs = new List<WitsmlLog>
                {
                    new()
                    {
                        UidWell = WellUid,
                        UidWellbore = WellboreUid,
                        Uid = LogUid,
                        IndexType = indexType,
                        IndexCurve = new WitsmlIndexCurve { Value = "Depth" },
                        LogCurveInfo = curves ?? new List<WitsmlLogCurveInfo>
                        {
                            new() { Mnemonic = "Depth", Unit = CommonConstants.Unit.Meter }
                        }
                    }
                }
            };
            _witsmlClient.Setup(client => client.GetFromStoreAsync(It.IsAny<WitsmlLogs>(), It.Is<OptionsIn>(o => o.ReturnElements == ReturnElements.HeaderOnly), null))
                .ReturnsAsync(log);
        }

        private static ImportLasFileJob CreateJob()
        {
            return new ImportLasFileJob
            {
                TargetLog = new ObjectReference { WellUid = WellUid, WellboreUid = WellboreUid, Uid = LogUid },
                UploadId = UploadId
            };
        }
    }
}
