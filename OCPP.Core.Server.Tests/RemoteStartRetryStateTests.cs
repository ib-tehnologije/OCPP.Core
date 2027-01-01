using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using OCPP.Core.Database;
using OCPP.Core.Server.Payments;
using OCPP.Core.Server.Payments.RemoteStartRetry;
using Xunit;
using static OCPP.Core.Server.Tests.RemoteStartRetryTestSupport;

namespace OCPP.Core.Server.Tests
{
    // The middleware keeps charge point state in a static dictionary; these classes replace it, so they run one at a time.
    [Collection("OcppMiddlewareStatusDictionary")]
    public class RemoteStartRetryStateTests
    {
        private static readonly IReadOnlyList<ReplugFaultRule> DefaultRules = RemoteStartRetryOptions.DefaultReplugFaultRules;

        // ---- classifier -------------------------------------------------------------------------------------

        [Fact]
        public void Classifier_DetectsVendorErrorCode304()
        {
            Assert.True(ConnectorFaultClassifier.IsReplugFault("OtherError", "304", null, "Alfen", DefaultRules));
            Assert.True(ConnectorFaultClassifier.IsReplugFault("NoError", " 304 ", "", "ALFEN", DefaultRules));
        }

        [Fact]
        public void Classifier_DetectsInfoTextWithoutVendorCode()
        {
            Assert.True(ConnectorFaultClassifier.IsReplugFault(
                "NoError", null, "Cable connected without tag remove cable retry", "Alfen", DefaultRules));
            Assert.True(ConnectorFaultClassifier.IsReplugFault(
                "NoError", null, "cable CONNECTED WITHOUT TAG", "Alfen", DefaultRules));
        }

        [Fact]
        public void Classifier_Alfen404LockFailureIsNotAReplugFault()
        {
            Assert.False(ConnectorFaultClassifier.IsReplugFault(
                "ConnectorLockFailure", "404", "Unable to lock charging cable, try again", "Alfen", DefaultRules));
        }

        [Fact]
        public void Classifier_CleanNotificationIsNotAFault()
        {
            Assert.False(ConnectorFaultClassifier.IsReplugFault("NoError", null, null, "Alfen", DefaultRules));
            Assert.False(ConnectorFaultClassifier.IsReplugFault(null, null, null, null, DefaultRules));
        }

        [Fact]
        public void Classifier_VendorMustMatch()
        {
            Assert.False(ConnectorFaultClassifier.IsReplugFault("OtherError", "304", "Cable connected without tag", "OtherVendor", DefaultRules));
            Assert.False(ConnectorFaultClassifier.IsReplugFault("OtherError", "304", null, null, DefaultRules));
            Assert.False(ConnectorFaultClassifier.IsReplugFault("OtherError", "304", null, "AlfenClone", DefaultRules));
        }

        [Theory]
        [InlineData("Alfen")]
        [InlineData("alfen")]
        [InlineData("Alfen BV")]
        [InlineData(" Alfen B.V. ")]
        public void Classifier_VendorMayContinueAfterTheRuleVendor(string vendor)
        {
            Assert.True(ConnectorFaultClassifier.IsReplugFault("OtherError", "304", null, vendor, DefaultRules));
            Assert.True(ConnectorFaultClassifier.IsReplugFault("OtherError", null, "Cable connected without tag remove cable retry", vendor, DefaultRules));
        }

        [Fact]
        public void Classifier_RuleWithoutVendorMatchesAnyVendor_AndAllCriteriaOfARuleMustMatch()
        {
            var rules = new[]
            {
                new ReplugFaultRule { VendorErrorCode = "77", InfoContains = "stuck" },
                new ReplugFaultRule { Vendor = "Alfen" } // no fault criterion: never matches
            };

            Assert.True(ConnectorFaultClassifier.IsReplugFault("OtherError", "77", "cable stuck", "Anyone", rules));
            Assert.False(ConnectorFaultClassifier.IsReplugFault("OtherError", "77", "fine", "Anyone", rules));
            Assert.False(ConnectorFaultClassifier.IsReplugFault("OtherError", "1", "stuck", "Alfen", rules));
            Assert.False(ConnectorFaultClassifier.IsReplugFault("OtherError", "304", null, "Alfen", null));
        }

        [Theory]
        [InlineData("Available", "NoError", null, true)]
        [InlineData("Faulted", "NoError", null, true)]
        [InlineData("Unavailable", "NoError", null, true)]
        [InlineData("Preparing", "NoError", null, false)]
        [InlineData("Preparing", "OtherError", "304", false)]
        [InlineData("Charging", "OtherError", "12", false)]
        [InlineData("SuspendedEVSE", "InternalError", null, true)]
        [InlineData("SuspendedEVSE", "NoError", "9", true)]
        [InlineData("SuspendedEVSE", "NoError", null, false)]
        public void Classifier_FaultAfterAccept(string status, string errorCode, string vendorCode, bool expected)
        {
            Assert.Equal(expected, ConnectorFaultClassifier.IsFaultAfterAccept(status, errorCode, vendorCode));
        }

        [Fact]
        public void Options_DefaultsAndConfiguredRulesReplaceTheDefaults()
        {
            var defaults = new RemoteStartRetryOptions();
            Assert.False(defaults.Enabled);
            Assert.Equal(2, defaults.MaxRetries);
            Assert.Equal(20, defaults.MinIntervalSeconds);
            Assert.Equal(3, defaults.ExtendMinutes);
            Assert.Equal(6, defaults.MaxExtensionMinutes);
            Assert.Equal(2, defaults.ReplugGraceMinutes);
            Assert.True(defaults.DeferStartOnReplugFault);
            Assert.Equal(2, defaults.EffectiveReplugFaultRules.Count);

            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Payments:RemoteStartRetry:Enabled"] = "true",
                ["Payments:RemoteStartRetry:ReplugFaultRules:0:Vendor"] = "Acme",
                ["Payments:RemoteStartRetry:ReplugFaultRules:0:VendorErrorCode"] = "9"
            }).Build();
            var bound = new RemoteStartRetryOptions();
            configuration.GetSection(RemoteStartRetryOptions.SectionName).Bind(bound);

            Assert.True(bound.Enabled);
            var rule = Assert.Single(bound.EffectiveReplugFaultRules);
            Assert.Equal("Acme", rule.Vendor);
        }

        [Fact]
        public void FaultSnapshot_DescriptionIsTruncatedTo100Characters()
        {
            var snapshot = new ConnectorFaultSnapshot
            {
                ErrorCode = "OtherError",
                VendorErrorCode = new string('9', 50),
                Info = new string('x', 50)
            };
            Assert.Equal(100, snapshot.Describe().Length);
            Assert.Equal("error=OtherError; vendorCode=304; info=abc",
                new ConnectorFaultSnapshot { ErrorCode = "OtherError", VendorErrorCode = "304", Info = "abc" }.Describe());
        }

        // ---- deadline math ----------------------------------------------------------------------------------

        [Fact]
        public void Deadline_ExtendsToNowPlusGrace_KeepsLargerCurrent_AndNeverPassesTheCap()
        {
            var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var authorized = now.AddMinutes(-4);
            var window = TimeSpan.FromMinutes(5);
            var maxExt = TimeSpan.FromMinutes(6);
            var grace = TimeSpan.FromMinutes(2);

            // current 1 minute ahead -> now + 2
            Assert.Equal(now.AddMinutes(2), RemoteStartDeadline.Extend(now.AddMinutes(1), now, grace, authorized, window, maxExt));
            // current already 3 minutes ahead -> unchanged
            Assert.Equal(now.AddMinutes(3), RemoteStartDeadline.Extend(now.AddMinutes(3), now, grace, authorized, window, maxExt));
            // cap = authorized + 11 = now + 7
            Assert.Equal(now.AddMinutes(7), RemoteStartDeadline.Extend(now.AddMinutes(1), now, TimeSpan.FromMinutes(30), authorized, window, maxExt));
            // a cap below the current deadline never shortens it
            Assert.Equal(now.AddMinutes(9), RemoteStartDeadline.Extend(now.AddMinutes(9), now, grace, authorized, window, TimeSpan.Zero));
            // without an authorization time the deadline is left alone
            Assert.Equal(now.AddMinutes(1), RemoteStartDeadline.Extend(now.AddMinutes(1), now, grace, null, window, maxExt));
        }

        // ---- hint resolver ----------------------------------------------------------------------------------

        private static ChargePaymentReservation Reservation(string status, bool awaitingPlug = false, bool replug = false, int retries = 0, int? tx = null) =>
            new ChargePaymentReservation
            {
                Status = status,
                AwaitingPlug = awaitingPlug,
                AwaitingReplugAtUtc = replug ? DateTime.UtcNow : (DateTime?)null,
                RemoteStartRetryCount = retries,
                TransactionId = tx
            };

        private static readonly RemoteStartRetryOptions On = new RemoteStartRetryOptions { Enabled = true, MaxRetries = 2 };
        private static readonly RemoteStartRetryOptions Off = new RemoteStartRetryOptions { Enabled = false };

        [Fact]
        public void Hint_TerminalOrLinkedReservationsHaveNone()
        {
            Assert.Null(PublicStartHintResolver.Resolve(null, false, On));
            Assert.Null(PublicStartHintResolver.Resolve(Reservation(PaymentReservationStatus.Charging), false, On));
            Assert.Null(PublicStartHintResolver.Resolve(Reservation(PaymentReservationStatus.StartTimeout, replug: true), true, On));
            Assert.Null(PublicStartHintResolver.Resolve(Reservation(PaymentReservationStatus.StartRequested, tx: 5), true, On));
            Assert.Null(PublicStartHintResolver.Resolve(Reservation(PaymentReservationStatus.Authorized), false, On));
        }

        [Fact]
        public void Hint_AuthorizedAwaitingPlug()
        {
            Assert.Equal("plug_cable", PublicStartHintResolver.Resolve(Reservation(PaymentReservationStatus.Authorized, awaitingPlug: true), false, On));
            Assert.Equal("plug_cable", PublicStartHintResolver.Resolve(Reservation(PaymentReservationStatus.Authorized, awaitingPlug: true), false, Off));
        }

        [Fact]
        public void Hint_AuthorizedAwaitingReplugAsksForReplugOnlyWhenEnabled()
        {
            var reservation = Reservation(PaymentReservationStatus.Authorized, awaitingPlug: true, replug: true);
            Assert.Equal("replug_cable", PublicStartHintResolver.Resolve(reservation, false, On));
            Assert.Equal("plug_cable", PublicStartHintResolver.Resolve(reservation, false, Off));
        }

        [Fact]
        public void Hint_StartRequestedStates()
        {
            Assert.Equal("starting", PublicStartHintResolver.Resolve(Reservation(PaymentReservationStatus.StartRequested), false, On));
            Assert.Equal("starting", PublicStartHintResolver.Resolve(Reservation(PaymentReservationStatus.StartRequested), false, Off));

            // awaiting re-plug, retries remain
            Assert.Equal("replug_cable", PublicStartHintResolver.Resolve(Reservation(PaymentReservationStatus.StartRequested, replug: true, retries: 1), false, On));
            // awaiting re-plug, retries used up
            Assert.Equal("start_stalled", PublicStartHintResolver.Resolve(Reservation(PaymentReservationStatus.StartRequested, replug: true, retries: 2), false, On));
            // retry disabled: nothing will react to a re-plug, so the customer is not asked for one
            Assert.Equal("starting", PublicStartHintResolver.Resolve(Reservation(PaymentReservationStatus.StartRequested, replug: true), true, Off));

            // live re-plug fault, not marked yet
            Assert.Equal("replug_cable", PublicStartHintResolver.Resolve(Reservation(PaymentReservationStatus.StartRequested), true, On));
            Assert.Equal("starting", PublicStartHintResolver.Resolve(Reservation(PaymentReservationStatus.StartRequested, retries: 2), true, On));
        }

        [Fact]
        public void Hint_AsksForTheConfirmationOnlyWhileItCanStillStart()
        {
            Assert.Equal("confirm_start", PublicStartHintResolver.Resolve(Reservation(PaymentReservationStatus.StartRequested, replug: true, retries: 1), false, On, true));
            Assert.Equal("confirm_start", PublicStartHintResolver.Resolve(Reservation(PaymentReservationStatus.Authorized, awaitingPlug: true, replug: true), false, On, true));
            Assert.Equal("start_stalled", PublicStartHintResolver.Resolve(Reservation(PaymentReservationStatus.StartRequested, replug: true, retries: 2), false, On, true));
            Assert.Equal("starting", PublicStartHintResolver.Resolve(Reservation(PaymentReservationStatus.StartRequested, replug: true), false, Off, true));
        }

        [Fact]
        public void ReplugPolicy_OnlyAQuickSeenReplugStartsAutomatically()
        {
            var now = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
            ChargePaymentReservation Waiting(int? unpluggedSecondsAgo) => new ChargePaymentReservation
            {
                Status = PaymentReservationStatus.StartRequested,
                AwaitingReplugAtUtc = now.AddMinutes(-3),
                ReplugUnpluggedAtUtc = unpluggedSecondsAgo.HasValue ? now.AddSeconds(-unpluggedSecondsAgo.Value) : (DateTime?)null
            };

            Assert.Equal(60, On.ReplugAutoStartSeconds);
            Assert.True(ReplugStartPolicy.MayStartAutomatically(Waiting(60), now, On));
            Assert.False(ReplugStartPolicy.MayStartAutomatically(Waiting(61), now, On));
            Assert.False(ReplugStartPolicy.MayStartAutomatically(Waiting(null), now, On));
            Assert.False(ReplugStartPolicy.MayStartAutomatically(Waiting(0), now, new RemoteStartRetryOptions { Enabled = true, ReplugAutoStartSeconds = 0 }));

            // Not waiting for a re-plug, or the feature is off: unchanged.
            Assert.True(ReplugStartPolicy.MayStartAutomatically(new ChargePaymentReservation(), now, On));
            Assert.True(ReplugStartPolicy.MayStartAutomatically(Waiting(500), now, Off));

            // After a failed re-send the cable has to be unplugged first; confirming again would change nothing.
            var failed = Waiting(null);
            failed.RemoteStartResult = "Retry:Rejected";
            Assert.False(ReplugStartPolicy.NeedsConfirmation(failed, now, On));
            failed.ReplugUnpluggedAtUtc = now.AddMinutes(-2);
            Assert.True(ReplugStartPolicy.NeedsConfirmation(failed, now, On));
        }

        // ---- marking through StatusNotification --------------------------------------------------------------

        private static void SendStatus(ControllerOCPP16 controller, OCPPMiddleware middleware, int connectorId, string status, string errorCode = "NoError", string vendorErrorCode = null, string info = null)
        {
            string payload = $"{{\"connectorId\":{connectorId},\"errorCode\":\"{errorCode}\",\"status\":\"{status}\"" +
                             (info != null ? $",\"info\":\"{info}\"" : string.Empty) +
                             (vendorErrorCode != null ? $",\"vendorErrorCode\":\"{vendorErrorCode}\"" : string.Empty) +
                             $",\"timestamp\":\"{DateTime.UtcNow:O}\"}}";
            var errorResult = controller.HandleStatusNotification(
                new OCPPMessage { MessageType = "2", UniqueId = Guid.NewGuid().ToString("N"), JsonPayload = payload },
                new OCPPMessage { MessageType = "3", UniqueId = "x" },
                middleware);
            Assert.Null(errorResult);
        }

        private static void WithStatusNotificationSetup(Action<string, ControllerOCPP16, OCPPMiddleware> test, string vendor = "Alfen", IDictionary<string, string>? config = null)
        {
            string databasePath = NewDatabasePath();
            try
            {
                using (var setup = CreateContext(databasePath))
                {
                    setup.ChargePoints.Add(new ChargePoint { ChargePointId = ChargePointId, Name = ChargePointId, ChargePointVendor = vendor });
                    setup.SaveChanges();
                }

                var middleware = config == null ? CreateMiddleware(databasePath) : CreateMiddleware(databasePath, config);
                using var db = CreateContext(databasePath);
                var status = new ChargePointStatus { Id = ChargePointId, Protocol = "ocpp1.6" };
                var controller = new ControllerOCPP16(
                    new ConfigurationBuilder().AddInMemoryCollection().Build(),
                    NullLoggerFactory.Instance,
                    status,
                    db);
                test(databasePath, controller, middleware);
            }
            finally
            {
                TryDelete(databasePath);
            }
        }

        private static ChargePaymentReservation Load(string databasePath, Guid id)
        {
            using var context = CreateContext(databasePath);
            return context.ChargePaymentReservations.AsNoTracking().Single(r => r.ReservationId == id);
        }

        private static void Add(string databasePath, params ChargePaymentReservation[] reservations)
        {
            using var context = CreateContext(databasePath);
            context.ChargePaymentReservations.AddRange(reservations);
            context.SaveChanges();
        }

        [Fact]
        public void StatusNotification_AvailableMarksAcceptedStartRequestedReservation()
        {
            WithStatusNotificationSetup((db, controller, middleware) =>
            {
                var reservation = NewStartRequestedReservation(deadline: DateTime.UtcNow.AddSeconds(30));
                Add(db, reservation);

                SendStatus(controller, middleware, 1, "Available");

                var saved = Load(db, reservation.ReservationId);
                Assert.Equal(PaymentReservationStatus.StartRequested, saved.Status);
                Assert.NotNull(saved.AwaitingReplugAtUtc);
                Assert.Equal("status=Available", saved.LastConnectorFault);
                // grace: now + 2 minutes (default), capped at authorized + 5 + 6
                Assert.InRange(saved.StartDeadlineAtUtc!.Value, DateTime.UtcNow.AddSeconds(100), DateTime.UtcNow.AddSeconds(125));
                Assert.Equal(0, saved.RemoteStartRetryCount);
            }, config: RetryConfig(true));
        }

        [Fact]
        public void StatusNotification_WithRetryDisabled_MarksButKeepsTheStartDeadline()
        {
            WithStatusNotificationSetup((db, controller, middleware) =>
            {
                DateTime deadline = DateTime.UtcNow.AddSeconds(30);
                var reservation = NewStartRequestedReservation(deadline: deadline);
                Add(db, reservation);

                SendStatus(controller, middleware, 1, "Available");

                var saved = Load(db, reservation.ReservationId);
                Assert.Equal(PaymentReservationStatus.StartRequested, saved.Status);
                Assert.NotNull(saved.AwaitingReplugAtUtc);
                Assert.Equal("status=Available", saved.LastConnectorFault);
                // No retry will follow, so the connector and the payment hold are not kept longer.
                Assert.Equal(deadline, saved.StartDeadlineAtUtc!.Value, TimeSpan.FromMilliseconds(1));
            });
        }

        [Fact]
        public void StatusNotification_Preparing304MarksAndKeepsTheFaultText()
        {
            WithStatusNotificationSetup((db, controller, middleware) =>
            {
                var reservation = NewStartRequestedReservation();
                Add(db, reservation);

                SendStatus(controller, middleware, 1, "Preparing", errorCode: "OtherError", vendorErrorCode: "304", info: "Cable connected without tag remove cable retry");

                var saved = Load(db, reservation.ReservationId);
                Assert.NotNull(saved.AwaitingReplugAtUtc);
                Assert.Contains("vendorCode=304", saved.LastConnectorFault);
                Assert.True(saved.LastConnectorFault!.Length <= 100);

                // The later clean Available keeps the more informative fault text.
                SendStatus(controller, middleware, 1, "Available");
                Assert.Contains("vendorCode=304", Load(db, reservation.ReservationId).LastConnectorFault);
            });
        }

        [Fact]
        public void StatusNotification_Preparing304ForAnotherVendorDoesNotMark()
        {
            WithStatusNotificationSetup((db, controller, middleware) =>
            {
                var reservation = NewStartRequestedReservation();
                Add(db, reservation);

                SendStatus(controller, middleware, 1, "Preparing", errorCode: "NoError", vendorErrorCode: "304");

                Assert.Null(Load(db, reservation.ReservationId).AwaitingReplugAtUtc);
            }, vendor: "SomeoneElse");
        }

        [Fact]
        public void StatusNotification_CleanPreparingDoesNotMark()
        {
            WithStatusNotificationSetup((db, controller, middleware) =>
            {
                var reservation = NewStartRequestedReservation();
                Add(db, reservation);

                SendStatus(controller, middleware, 1, "Preparing");

                Assert.Null(Load(db, reservation.ReservationId).AwaitingReplugAtUtc);
            });
        }

        [Fact]
        public void StatusNotification_DoesNotMarkOtherReservations()
        {
            WithStatusNotificationSetup((db, controller, middleware) =>
            {
                // One reservation per connector; the status notification below only concerns connector 1 or the one named.
                var authorized = NewStartRequestedReservation(connectorId: 1);
                authorized.Status = PaymentReservationStatus.Authorized;
                authorized.RemoteStartAcceptedAtUtc = null;
                var terminal = NewStartRequestedReservation(connectorId: 2);
                terminal.Status = PaymentReservationStatus.StartTimeout;
                var otherConnector = NewStartRequestedReservation(connectorId: 4);
                var expired = NewStartRequestedReservation(connectorId: 5, deadline: DateTime.UtcNow.AddSeconds(-5));
                var neverAccepted = NewStartRequestedReservation(connectorId: 6, accepted: false);
                var linked = NewStartRequestedReservation(connectorId: 7);
                linked.TransactionId = 42;
                Add(db, authorized, terminal, otherConnector, expired, neverAccepted, linked);

                foreach (int connectorId in new[] { 1, 2, 3, 5, 6, 7 })
                {
                    SendStatus(controller, middleware, connectorId, "Available");
                }

                foreach (var untouched in new[] { authorized, terminal, otherConnector, expired, neverAccepted, linked })
                {
                    Assert.Null(Load(db, untouched.ReservationId).AwaitingReplugAtUtc);
                }

                // Control: the same signal on the matching connector marks.
                SendStatus(controller, middleware, 4, "Available");
                Assert.NotNull(Load(db, otherConnector.ReservationId).AwaitingReplugAtUtc);
            });
        }

        // ---- cleanup race -----------------------------------------------------------------------------------

        private sealed class ExtendDeadlineAfterStartQueryInterceptor : DbCommandInterceptor
        {
            private readonly string _databasePath;
            private readonly Guid _reservationId;
            private bool _armed;
            private bool _done;

            public ExtendDeadlineAfterStartQueryInterceptor(string databasePath, Guid reservationId)
            {
                _databasePath = databasePath;
                _reservationId = reservationId;
            }

            public bool Fired => _done;
            public Exception Failure { get; private set; }

            public override InterceptionResult<System.Data.Common.DbDataReader> ReaderExecuting(
                System.Data.Common.DbCommand command,
                CommandEventData eventData,
                InterceptionResult<System.Data.Common.DbDataReader> result)
            {
                Observe(command);
                return result;
            }

            public override ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
                System.Data.Common.DbCommand command,
                CommandEventData eventData,
                InterceptionResult<System.Data.Common.DbDataReader> result,
                System.Threading.CancellationToken cancellationToken = default)
            {
                Observe(command);
                return new ValueTask<InterceptionResult<System.Data.Common.DbDataReader>>(result);
            }

            private void Observe(System.Data.Common.DbCommand command)
            {
                if (_done) return;
                if (_armed)
                {
                    // The first statement after the start-timeout query: a status notification extends the deadline now.
                    _done = true;
                    try
                    {
                    using var connection = new SqliteConnection($"Data Source={_databasePath}");
                    connection.Open();
                    using var update = connection.CreateCommand();
                    update.CommandText = "UPDATE ChargePaymentReservation SET StartDeadlineAtUtc = $d WHERE ReservationId = $id";
                    update.Parameters.AddWithValue("$d", DateTime.UtcNow.AddMinutes(2).ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF"));
                    update.Parameters.AddWithValue("$id", _reservationId.ToString().ToUpperInvariant());
                    update.ExecuteNonQuery();
                    }
                    catch (Exception ex)
                    {
                        Failure = ex;
                    }

                    return;
                }

                if (System.Text.RegularExpressions.Regex.IsMatch(command.CommandText, "\"StartDeadlineAtUtc\"\\s*<="))
                {
                    _armed = true;
                }
            }
        }

        [Fact]
        public async Task Cleanup_LosesWhenTheDeadlineWasExtendedAfterTheSweepReadTheReservation()
        {
            string databasePath = NewDatabasePath();
            try
            {
                var reservation = NewStartRequestedReservation(deadline: DateTime.UtcNow.AddSeconds(-30));
                using (var setup = CreateContext(databasePath))
                {
                    setup.ChargePaymentReservations.Add(reservation);
                    setup.SaveChanges();
                }

                var interceptor = new ExtendDeadlineAfterStartQueryInterceptor(databasePath, reservation.ReservationId);
                var coordinator = new RecordingPaymentCoordinator();
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection().Build());
                services.AddDbContext<OCPPCoreContext>(o => o.UseSqlite($"Data Source={databasePath}").AddInterceptors(interceptor));
                services.AddSingleton<IPaymentCoordinator>(coordinator);
                using var provider = services.BuildServiceProvider();

                var service = new CleanupServiceHarness(
                    provider.GetRequiredService<IServiceScopeFactory>(),
                    provider.GetRequiredService<IConfiguration>());

                await service.RunOnce();

                Assert.Null(interceptor.Failure);
                Assert.True(interceptor.Fired, "the test did not extend the deadline between the sweep's read and its update");
                var saved = Load(databasePath, reservation.ReservationId);
                Assert.Equal(PaymentReservationStatus.StartRequested, saved.Status);
                Assert.Empty(coordinator.CancelCalls);
            }
            finally
            {
                TryDelete(databasePath);
            }
        }

        [Fact]
        public async Task Cleanup_StillClosesAnExpiredStartOnSqlite()
        {
            string databasePath = NewDatabasePath();
            try
            {
                var reservation = NewStartRequestedReservation(deadline: DateTime.UtcNow.AddSeconds(-30));
                using (var setup = CreateContext(databasePath))
                {
                    setup.ChargePaymentReservations.Add(reservation);
                    setup.SaveChanges();
                }

                var coordinator = new RecordingPaymentCoordinator();
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection().Build());
                services.AddDbContext<OCPPCoreContext>(o => o.UseSqlite($"Data Source={databasePath}"));
                services.AddSingleton<IPaymentCoordinator>(coordinator);
                using var provider = services.BuildServiceProvider();

                await new CleanupServiceHarness(
                    provider.GetRequiredService<IServiceScopeFactory>(),
                    provider.GetRequiredService<IConfiguration>()).RunOnce();

                Assert.Equal(PaymentReservationStatus.StartTimeout, Load(databasePath, reservation.ReservationId).Status);
                Assert.Single(coordinator.CancelCalls);
            }
            finally
            {
                TryDelete(databasePath);
            }
        }

        // ---- Payments/Status payload ------------------------------------------------------------------------

        private static async Task<JObject> GetStatusPayload(OCPPMiddleware middleware, string databasePath, Guid reservationId)
        {
            var httpContext = new DefaultHttpContext();
            httpContext.Request.Method = "GET";
            httpContext.Request.QueryString = new QueryString($"?reservationId={reservationId}");
            httpContext.Response.Body = new MemoryStream();

            var method = typeof(OCPPMiddleware).GetMethod("HandlePaymentStatusAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(method);
            using (var context = CreateContext(databasePath))
            {
                await (Task)method.Invoke(middleware, new object[] { httpContext, context });
            }

            httpContext.Response.Body.Position = 0;
            using var reader = new StreamReader(httpContext.Response.Body);
            return JObject.Parse(await reader.ReadToEndAsync());
        }

        [Fact]
        public async Task StatusPayload_ContainsStartHintAndRetryCounters()
        {
            string databasePath = NewDatabasePath();
            try
            {
                var reservation = NewStartRequestedReservation();
                reservation.AwaitingReplugAtUtc = DateTime.UtcNow;
                reservation.RemoteStartRetryCount = 1;
                Add(databasePath, reservation);

                var enabled = await GetStatusPayload(CreateMiddleware(databasePath, RetryConfig(true)), databasePath, reservation.ReservationId);
                Assert.Equal("replug_cable", enabled["startHint"]?.Value<string>());
                Assert.Equal(1, enabled["remoteStartRetryCount"]?.Value<int>());
                Assert.Equal(2, enabled["remoteStartRetryMax"]?.Value<int>());

                var disabled = await GetStatusPayload(CreateMiddleware(databasePath), databasePath, reservation.ReservationId);
                Assert.Equal("starting", disabled["startHint"]?.Value<string>());
                Assert.Equal(0, disabled["remoteStartRetryMax"]?.Value<int>());
            }
            finally
            {
                TryDelete(databasePath);
            }
        }

        [Fact]
        public async Task StatusPayload_ShowsReplugForALiveFaultAndKeepsAwaitingPlug()
        {
            string databasePath = NewDatabasePath();
            var previous = ReplaceChargePointStatuses(new Dictionary<string, ChargePointStatus>
            {
                [ChargePointId] = new ChargePointStatus
                {
                    Id = ChargePointId,
                    Protocol = "ocpp1.6",
                    OnlineConnectors = new Dictionary<int, OnlineConnectorStatus>
                    {
                        [1] = new OnlineConnectorStatus
                        {
                            Status = ConnectorStatusEnum.Preparing,
                            OcppStatus = "Preparing",
                            LastErrorCode = "OtherError",
                            LastVendorErrorCode = "304",
                            LastFaultAtUtc = DateTimeOffset.UtcNow
                        }
                    }
                }
            });
            try
            {
                using (var setup = CreateContext(databasePath))
                {
                    setup.ChargePoints.Add(new ChargePoint { ChargePointId = ChargePointId, Name = ChargePointId, ChargePointVendor = "Alfen" });
                    setup.SaveChanges();
                }

                var reservation = NewStartRequestedReservation();
                Add(databasePath, reservation);

                var payload = await GetStatusPayload(CreateMiddleware(databasePath, RetryConfig(true)), databasePath, reservation.ReservationId);
                Assert.Equal("replug_cable", payload["startHint"]?.Value<string>());
                Assert.True(payload.ContainsKey("awaitingPlug"));
                // the fault itself is not part of /API/Status serialization
                Assert.DoesNotContain("304", Newtonsoft.Json.JsonConvert.SerializeObject(new ChargePointStatus
                {
                    OnlineConnectors = new Dictionary<int, OnlineConnectorStatus>
                    {
                        [1] = new OnlineConnectorStatus { LastVendorErrorCode = "304", LastFaultAtUtc = DateTimeOffset.UtcNow }
                    }
                }));
            }
            finally
            {
                ReplaceChargePointStatuses(previous);
                TryDelete(databasePath);
            }
        }
    }
}
