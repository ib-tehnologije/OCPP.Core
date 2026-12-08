using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OCPP.Core.Database;
using OCPP.Core.Server.Payments;
using OCPP.Core.Server.Payments.RemoteStartRetry;
using Xunit;
using static OCPP.Core.Server.Tests.RemoteStartRetryTestSupport;

namespace OCPP.Core.Server.Tests
{
    // The middleware keeps charge point state in a static dictionary; these classes replace it, so they run one at a time.
    [Collection("OcppMiddlewareStatusDictionary")]
    public class RemoteStartRetrySendTests
    {
        /// <summary>One charge point with a fake socket, a middleware and a 1.6 controller sharing the same live status.</summary>
        private sealed class Harness : IDisposable
        {
            private readonly Dictionary<string, ChargePointStatus> _previousStatuses;
            private readonly OCPPCoreContext _controllerDb;

            public Harness(IDictionary<string, string> config, string vendor = "Alfen")
            {
                DatabasePath = NewDatabasePath();
                using (var setup = CreateContext(DatabasePath))
                {
                    setup.ChargePoints.Add(new ChargePoint { ChargePointId = ChargePointId, Name = ChargePointId, ChargePointVendor = vendor });
                    setup.SaveChanges();
                }

                Config = config;
                Coordinator = new RetryNoopPaymentCoordinator();
                Middleware = CreateMiddleware(DatabasePath, config, Coordinator);
                Socket = new RecordingChargePointSocket();
                Socket.Middlewares.Add(Middleware);
                Status = new ChargePointStatus { Id = ChargePointId, Protocol = "ocpp1.6", WebSocket = Socket };
                _previousStatuses = ReplaceChargePointStatuses(new Dictionary<string, ChargePointStatus> { [ChargePointId] = Status });
                _controllerDb = CreateContext(DatabasePath);
                Controller = new ControllerOCPP16(
                    new ConfigurationBuilder().AddInMemoryCollection(config).Build(),
                    NullLoggerFactory.Instance,
                    Status,
                    _controllerDb);
            }

            public string DatabasePath { get; }
            public IDictionary<string, string> Config { get; }
            public RetryNoopPaymentCoordinator Coordinator { get; }
            public OCPPMiddleware Middleware { get; }
            public RecordingChargePointSocket Socket { get; }
            public ChargePointStatus Status { get; }
            public ControllerOCPP16 Controller { get; }

            public Guid AddReservation(ChargePaymentReservation reservation)
            {
                using var context = CreateContext(DatabasePath);
                context.ChargePaymentReservations.Add(reservation);
                context.SaveChanges();
                return reservation.ReservationId;
            }

            public ChargePaymentReservation Load(Guid id)
            {
                using var context = CreateContext(DatabasePath);
                return context.ChargePaymentReservations.AsNoTracking().Single(r => r.ReservationId == id);
            }

            public void Update(Guid id, Action<ChargePaymentReservation> change)
            {
                using var context = CreateContext(DatabasePath);
                var reservation = context.ChargePaymentReservations.Single(r => r.ReservationId == id);
                change(reservation);
                context.SaveChanges();
            }

            public List<MessageLog> RetryLogs()
            {
                using var context = CreateContext(DatabasePath);
                return context.MessageLogs.AsNoTracking().Where(m => m.Message == "RemoteStartRetry").ToList();
            }

            public void SendStatus(int connectorId, string status, string errorCode = "NoError", string vendorErrorCode = null, string info = null)
            {
                string payload = $"{{\"connectorId\":{connectorId},\"errorCode\":\"{errorCode}\",\"status\":\"{status}\"" +
                                 (info != null ? $",\"info\":\"{info}\"" : string.Empty) +
                                 (vendorErrorCode != null ? $",\"vendorErrorCode\":\"{vendorErrorCode}\"" : string.Empty) +
                                 $",\"timestamp\":\"{DateTime.UtcNow:O}\"}}";
                var error = Controller.HandleStatusNotification(
                    new OCPPMessage { MessageType = "2", UniqueId = Guid.NewGuid().ToString("N"), JsonPayload = payload },
                    new OCPPMessage { MessageType = "3", UniqueId = "x" },
                    Middleware);
                Assert.Null(error);
            }

            public void Replug(int connectorId = 1)
            {
                SendStatus(connectorId, "Available");
                SendStatus(connectorId, "Preparing");
            }

            public async Task<(string Status, string Reason)> StartPaymentReservation(Guid id)
            {
                var method = typeof(OCPPMiddleware).GetMethod("TryStartPaymentReservationAsync", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(method);
                using var context = CreateContext(DatabasePath);
                var task = (Task)method.Invoke(Middleware, new object[] { context, id, "Test" });
                await task;
                var result = task.GetType().GetProperty("Result").GetValue(task);
                return ((string)result.GetType().GetField("Item1").GetValue(result), (string)result.GetType().GetField("Item2").GetValue(result));
            }

            public void Dispose()
            {
                ReplaceChargePointStatuses(_previousStatuses);
                _controllerDb.Dispose();
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                TryDelete(DatabasePath);
            }
        }

        private static async Task Settle() => await Task.Delay(300);

        [Fact]
        public async Task Replug_SendsExactlyOneRemoteStart_AndExtendsTheDeadline()
        {
            using var harness = new Harness(RetryConfig());
            var id = harness.AddReservation(NewStartRequestedReservation(deadline: DateTime.UtcNow.AddSeconds(40)));

            harness.Replug();
            await WaitUntilAsync(() => harness.Load(id).RemoteStartRetryCount == 1 && harness.Load(id).AwaitingReplugAtUtc == null);
            await Settle();

            var saved = harness.Load(id);
            Assert.Equal(1, harness.Socket.RemoteStartCount);
            Assert.Equal(PaymentReservationStatus.StartRequested, saved.Status);
            Assert.Equal(1, saved.RemoteStartRetryCount);
            Assert.Null(saved.AwaitingReplugAtUtc);
            Assert.Equal("Accepted", saved.RemoteStartResult);
            // now + ExtendMinutes (3), well below the cap of authorization + 5 + 6 minutes
            Assert.InRange(saved.StartDeadlineAtUtc!.Value, DateTime.UtcNow.AddSeconds(150), DateTime.UtcNow.AddSeconds(190));
            Assert.Empty(harness.Coordinator.CancelIntentCalls);

            var log = Assert.Single(harness.RetryLogs());
            Assert.Contains($"reservation={id}", log.Result);
            Assert.Contains("attempt=1/2", log.Result);
            Assert.Contains("result=Accepted", log.Result);
            Assert.Contains("reason=Preparing", log.Result);
            Assert.Equal(1, log.ConnectorId);
        }

        [Fact]
        public async Task Preparing_WithoutAMark_SendsNothing()
        {
            using var harness = new Harness(RetryConfig());
            var id = harness.AddReservation(NewStartRequestedReservation());

            harness.SendStatus(1, "Preparing");
            await Settle();

            Assert.Equal(0, harness.Socket.RemoteStartCount);
            Assert.Equal(0, harness.Load(id).RemoteStartRetryCount);
            Assert.Equal("NoCandidate", await harness.Middleware.TryRetryRemoteStartAsync(ChargePointId, 1, "Test"));
        }

        [Fact]
        public async Task Preparing304_MarksAndSendsNothing()
        {
            using var harness = new Harness(RetryConfig());
            var id = harness.AddReservation(NewStartRequestedReservation());

            harness.SendStatus(1, "Preparing", errorCode: "OtherError", vendorErrorCode: "304", info: "Cable connected without tag remove cable retry");
            await Settle();

            var saved = harness.Load(id);
            Assert.Equal(0, harness.Socket.RemoteStartCount);
            Assert.NotNull(saved.AwaitingReplugAtUtc);
            Assert.Equal(0, saved.RemoteStartRetryCount);
        }

        [Fact]
        public async Task ThreeReplugCycles_SendAtMostMaxRetries_AndThenReportAStall()
        {
            using var harness = new Harness(RetryConfig(true, ("MaxRetries", "2")));
            var id = harness.AddReservation(NewStartRequestedReservation());

            for (int cycle = 1; cycle <= 3; cycle++)
            {
                harness.Replug();
                if (cycle <= 2)
                {
                    int expected = cycle;
                    await WaitUntilAsync(() =>
                    {
                        var r = harness.Load(id);
                        return r.RemoteStartRetryCount == expected && r.AwaitingReplugAtUtc == null;
                    });
                }

                await Settle();
            }

            var saved = harness.Load(id);
            Assert.Equal(2, harness.Socket.RemoteStartCount);
            Assert.Equal(2, saved.RemoteStartRetryCount);
            Assert.Equal(PaymentReservationStatus.StartRequested, saved.Status);

            // the third cycle marked it again, but no retries are left
            Assert.NotNull(saved.AwaitingReplugAtUtc);
            Assert.Equal("start_stalled", PublicStartHintResolver.Resolve(saved, false, new RemoteStartRetryOptions { Enabled = true, MaxRetries = 2 }));
        }

        [Fact]
        public async Task RejectedRetry_KeepsTheReservationStartRequested_NeverCancelsTheHold_AndAllowsAnotherRetry()
        {
            using var harness = new Harness(RetryConfig());
            harness.Socket.Answer = () => "{\"status\":\"Rejected\"}";
            var id = harness.AddReservation(NewStartRequestedReservation());

            harness.Replug();
            await WaitUntilAsync(() => harness.Load(id).RemoteStartResult == "Retry:Rejected");

            var saved = harness.Load(id);
            Assert.Equal(PaymentReservationStatus.StartRequested, saved.Status);
            Assert.Equal(1, saved.RemoteStartRetryCount);
            Assert.NotNull(saved.AwaitingReplugAtUtc);
            Assert.Contains("Rejected", saved.LastError);
            Assert.Empty(harness.Coordinator.CancelIntentCalls);
            Assert.Null(saved.FailureCode);

            harness.Socket.Answer = () => "{\"status\":\"Accepted\"}";
            harness.Replug();
            await WaitUntilAsync(() => harness.Load(id).RemoteStartResult == "Accepted" && harness.Load(id).RemoteStartRetryCount == 2);
            Assert.Equal(2, harness.Socket.RemoteStartCount);
        }

        [Fact]
        public async Task TimedOutRetry_BlocksTheNextOneUntilTheChargerTimeoutHasPassed()
        {
            using var harness = new Harness(RetryConfig());
            harness.Socket.Answer = () => "{\"status\":\"Timeout\"}";
            var id = harness.AddReservation(NewStartRequestedReservation());

            harness.Replug();
            await WaitUntilAsync(() => harness.Load(id).RemoteStartResult == "Retry:Timeout");
            Assert.Equal(PaymentReservationStatus.StartRequested, harness.Load(id).Status);

            harness.Socket.Answer = () => "{\"status\":\"Accepted\"}";
            harness.SendStatus(1, "Available");
            Assert.Equal("RecentRemoteStart", await harness.Middleware.TryRetryRemoteStartAsync(ChargePointId, 1, "Test"));
            Assert.Equal(1, harness.Socket.RemoteStartCount);

            // after the charger timeout window it may retry
            harness.Update(id, r => r.RemoteStartSentAtUtc = DateTime.UtcNow.AddMinutes(-5));
            Assert.Equal("Accepted", await harness.Middleware.TryRetryRemoteStartAsync(ChargePointId, 1, "Test"));
            Assert.Equal(2, harness.Socket.RemoteStartCount);
        }

        [Fact]
        public async Task MinimumInterval_BlocksAQuickSecondStart()
        {
            using var harness = new Harness(RetryConfig(true, ("MinIntervalSeconds", "120")));
            var id = harness.AddReservation(NewStartRequestedReservation(sentAt: DateTime.UtcNow.AddSeconds(-10)));

            harness.SendStatus(1, "Available");
            Assert.Equal("TooSoon", await harness.Middleware.TryRetryRemoteStartAsync(ChargePointId, 1, "Test"));
            Assert.Equal(0, harness.Socket.RemoteStartCount);
            Assert.Equal(0, harness.Load(id).RemoteStartRetryCount);
        }

        [Fact]
        public async Task FlagOff_MarksButNeverSends()
        {
            using var harness = new Harness(RetryConfig(false));
            var id = harness.AddReservation(NewStartRequestedReservation());

            harness.Replug();
            await Settle();

            var saved = harness.Load(id);
            Assert.Equal(0, harness.Socket.RemoteStartCount);
            Assert.NotNull(saved.AwaitingReplugAtUtc);
            Assert.Equal(0, saved.RemoteStartRetryCount);
            Assert.Equal("Disabled", await harness.Middleware.TryRetryRemoteStartAsync(ChargePointId, 1, "Test"));
        }

        [Fact]
        public async Task TwoMiddlewareInstances_SendOnce()
        {
            using var harness = new Harness(RetryConfig());
            var second = CreateMiddleware(harness.DatabasePath, harness.Config, harness.Coordinator);
            harness.Socket.Middlewares.Add(second);
            var id = harness.AddReservation(NewStartRequestedReservation());
            harness.SendStatus(1, "Available");

            // Slow the answer so both instances have read the same row before one of them claims it.
            harness.Socket.BeforeAnswer = () => Task.Delay(150);
            var results = await Task.WhenAll(
                Task.Run(() => harness.Middleware.TryRetryRemoteStartAsync(ChargePointId, 1, "Test")),
                Task.Run(() => second.TryRetryRemoteStartAsync(ChargePointId, 1, "Test")));

            Assert.Equal(1, harness.Socket.RemoteStartCount);
            Assert.Equal(1, harness.Load(id).RemoteStartRetryCount);
            Assert.Equal(1, results.Count(r => r == "Accepted"));
            Assert.Single(results.Where(r => r != "Accepted"), r => r == "ClaimLost" || r == "NoCandidate" || r == "TooSoon" || r == "StartInProgress");
        }

        [Fact]
        public async Task LateStartTransactionDuringTheRetry_WinsAndTheRetryResultIsNotWritten()
        {
            using var harness = new Harness(RetryConfig());
            var id = harness.AddReservation(NewStartRequestedReservation());
            harness.Update(id, r => r.RemoteStartResult = "Seeded");
            harness.SendStatus(1, "Available");

            harness.Socket.BeforeAnswer = () =>
            {
                // the charger's StartTransaction for the earlier start arrives while the retry waits for its answer
                harness.Update(id, r =>
                {
                    r.Status = PaymentReservationStatus.Charging;
                    r.TransactionId = 77;
                });
                return Task.CompletedTask;
            };

            Assert.Equal("Accepted", await harness.Middleware.TryRetryRemoteStartAsync(ChargePointId, 1, "Test"));

            var saved = harness.Load(id);
            Assert.Equal(PaymentReservationStatus.Charging, saved.Status);
            Assert.Equal(77, saved.TransactionId);
            Assert.Equal("Seeded", saved.RemoteStartResult);
            Assert.Equal("NoCandidate", await harness.Middleware.TryRetryRemoteStartAsync(ChargePointId, 1, "Test"));
            Assert.Equal(1, harness.Socket.RemoteStartCount);
        }

        [Fact]
        public async Task NoRetryAfterTheDeadline_OnAnotherConnector_OrAfterLinking()
        {
            using var harness = new Harness(RetryConfig());
            var expired = harness.AddReservation(NewStartRequestedReservation(connectorId: 1, deadline: DateTime.UtcNow.AddSeconds(-1)));
            var linked = NewStartRequestedReservation(connectorId: 3);
            linked.TransactionId = 5;
            harness.AddReservation(linked);
            harness.Update(expired, r => r.AwaitingReplugAtUtc = DateTime.UtcNow);
            harness.Update(linked.ReservationId, r => r.AwaitingReplugAtUtc = DateTime.UtcNow);

            Assert.Equal("NoCandidate", await harness.Middleware.TryRetryRemoteStartAsync(ChargePointId, 1, "Test"));
            Assert.Equal("NoCandidate", await harness.Middleware.TryRetryRemoteStartAsync(ChargePointId, 2, "Test"));
            Assert.Equal("NoCandidate", await harness.Middleware.TryRetryRemoteStartAsync(ChargePointId, 3, "Test"));
            Assert.Equal(0, harness.Socket.RemoteStartCount);
        }

        [Fact]
        public async Task OfflineCharger_DoesNotConsumeARetry()
        {
            using var harness = new Harness(RetryConfig());
            var id = harness.AddReservation(NewStartRequestedReservation());
            harness.SendStatus(1, "Available");
            harness.Status.WebSocket = null;

            Assert.Equal("Offline", await harness.Middleware.TryRetryRemoteStartAsync(ChargePointId, 1, "Test"));
            Assert.Equal(0, harness.Load(id).RemoteStartRetryCount);
        }

        // ---- pre-send deferral ------------------------------------------------------------------------------

        private static ChargePaymentReservation NewAuthorizedReservation()
        {
            var reservation = NewStartRequestedReservation();
            reservation.Status = PaymentReservationStatus.Authorized;
            reservation.RemoteStartSentAtUtc = null;
            reservation.RemoteStartResult = null;
            reservation.RemoteStartAcceptedAtUtc = null;
            reservation.StartDeadlineAtUtc = DateTime.UtcNow.AddSeconds(45);
            return reservation;
        }

        [Fact]
        public async Task PreSendDeferral_On304_ThenACleanPreparingStartsIt()
        {
            using var harness = new Harness(RetryConfig());
            var id = harness.AddReservation(NewAuthorizedReservation());

            // Cable plugged in for minutes: Preparing with vendor error 304 when the payment is confirmed.
            harness.SendStatus(1, "Preparing", errorCode: "OtherError", vendorErrorCode: "304", info: "Cable connected without tag remove cable retry");

            var deferred = await harness.StartPaymentReservation(id);
            Assert.Equal(PaymentReservationStatus.Authorized, deferred.Status);
            Assert.Equal("AwaitingReplug", deferred.Reason);
            var afterDefer = harness.Load(id);
            Assert.Equal(0, harness.Socket.RemoteStartCount);
            Assert.Equal(PaymentReservationStatus.Authorized, afterDefer.Status);
            Assert.True(afterDefer.AwaitingPlug);
            Assert.NotNull(afterDefer.AwaitingReplugAtUtc);
            Assert.Contains("vendorCode=304", afterDefer.LastConnectorFault);
            Assert.Equal("replug_cable", PublicStartHintResolver.Resolve(afterDefer, false, new RemoteStartRetryOptions { Enabled = true }));
            Assert.InRange(afterDefer.StartDeadlineAtUtc!.Value, DateTime.UtcNow.AddSeconds(100), DateTime.UtcNow.AddSeconds(130));

            // Preparing again with the fault does not trigger the awaiting-plug claim.
            harness.SendStatus(1, "Preparing", errorCode: "OtherError", vendorErrorCode: "304");
            await Settle();
            Assert.Equal(0, harness.Socket.RemoteStartCount);
            Assert.Equal(PaymentReservationStatus.Authorized, harness.Load(id).Status);

            // The re-plug: Available, then a clean Preparing starts it through the awaiting-plug claim.
            harness.Replug();
            await WaitUntilAsync(() => harness.Load(id).Status == PaymentReservationStatus.StartRequested);
            await Settle();

            var started = harness.Load(id);
            Assert.Equal(1, harness.Socket.RemoteStartCount);
            Assert.Equal("Accepted", started.RemoteStartResult);
            Assert.Null(started.AwaitingReplugAtUtc);
            Assert.False(started.AwaitingPlug ?? true);
            Assert.Equal(0, started.RemoteStartRetryCount);
            Assert.Empty(harness.RetryLogs());
        }

        [Fact]
        public async Task PreSendDeferral_MarksAReservationThatAlreadyWaitsForTheCable()
        {
            using var harness = new Harness(RetryConfig());
            var reservation = NewAuthorizedReservation();
            reservation.AwaitingPlug = true;
            var id = harness.AddReservation(reservation);

            harness.SendStatus(1, "Preparing", errorCode: "OtherError", vendorErrorCode: "304");
            await Settle();

            var saved = harness.Load(id);
            Assert.Equal(0, harness.Socket.RemoteStartCount);
            Assert.Equal(PaymentReservationStatus.Authorized, saved.Status);
            Assert.NotNull(saved.AwaitingReplugAtUtc);
        }

        [Fact]
        public async Task PreSendDeferral_IsOffWithTheFlagOffOrDeferralDisabled()
        {
            foreach (var config in new[] { RetryConfig(false), RetryConfig(true, ("DeferStartOnReplugFault", "false")) })
            {
                using var harness = new Harness(config);
                var id = harness.AddReservation(NewAuthorizedReservation());
                harness.SendStatus(1, "Preparing", errorCode: "OtherError", vendorErrorCode: "304");

                var result = await harness.StartPaymentReservation(id);

                Assert.Equal(PaymentReservationStatus.StartRequested, result.Status);
                Assert.Equal(1, harness.Socket.RemoteStartCount);
            }
        }
    }
}
