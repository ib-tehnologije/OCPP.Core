using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OCPP.Core.Database;
using OCPP.Core.Server.Payments;
using Xunit;

namespace OCPP.Core.Server.Tests
{
    /// <summary>Shared helpers for the remote start retry tests (SQLite, middleware, fake charge point socket).</summary>
    internal static class RemoteStartRetryTestSupport
    {
        public const string ChargePointId = "CP-RETRY";

        public static string NewDatabasePath() =>
            Path.Combine(Path.GetTempPath(), $"ocpp-remote-start-retry-{Guid.NewGuid():N}.sqlite");

        public static OCPPCoreContext CreateContext(string databasePath)
        {
            var options = new DbContextOptionsBuilder<OCPPCoreContext>()
                .UseSqlite($"Data Source={databasePath}")
                .Options;
            var context = new OCPPCoreContext(options);
            context.Database.EnsureCreated();
            return context;
        }

        public static IServiceProvider CreateServiceProvider(string databasePath)
        {
            return new ServiceCollection()
                .AddDbContext<OCPPCoreContext>(options => options.UseSqlite($"Data Source={databasePath}"))
                .BuildServiceProvider();
        }

        public static OCPPMiddleware CreateMiddleware(
            string databasePath,
            IDictionary<string, string> config = null,
            IPaymentCoordinator coordinator = null)
        {
            var services = CreateServiceProvider(databasePath);
            var mediator = new StartChargingMediator();
            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(config ?? new Dictionary<string, string>())
                .Build();

            return new OCPPMiddleware(
                _ => Task.CompletedTask,
                NullLoggerFactory.Instance,
                configuration,
                services.GetRequiredService<IServiceScopeFactory>(),
                coordinator ?? new RetryNoopPaymentCoordinator(),
                mediator,
                new ReservationLinkService(mediator),
                new OcppMessageDumpService(configuration, NullLogger<OcppMessageDumpService>.Instance));
        }

        public static IDictionary<string, string> RetryConfig(bool enabled = true, params (string Key, string Value)[] extra)
        {
            var config = new Dictionary<string, string>
            {
                ["Payments:RemoteStartRetry:Enabled"] = enabled ? "true" : "false",
                ["Payments:RemoteStartRetry:MinIntervalSeconds"] = "0"
            };
            foreach (var (key, value) in extra)
            {
                config["Payments:RemoteStartRetry:" + key] = value;
            }

            return config;
        }

        public static ChargePaymentReservation NewStartRequestedReservation(
            Guid? id = null,
            string chargePointId = ChargePointId,
            int connectorId = 1,
            DateTime? deadline = null,
            DateTime? sentAt = null,
            bool accepted = true)
        {
            var now = DateTime.UtcNow;
            return new ChargePaymentReservation
            {
                ReservationId = id ?? Guid.NewGuid(),
                ChargePointId = chargePointId,
                ConnectorId = connectorId,
                ChargeTagId = "WEB-RETRY",
                OcppIdTag = "RETRY001",
                Currency = "eur",
                Status = PaymentReservationStatus.StartRequested,
                StripePaymentIntentId = "pi_retry",
                CreatedAtUtc = now.AddMinutes(-4),
                UpdatedAtUtc = now.AddMinutes(-3),
                AuthorizedAtUtc = now.AddMinutes(-3),
                StartDeadlineAtUtc = deadline ?? now.AddMinutes(2),
                RemoteStartSentAtUtc = sentAt ?? now.AddMinutes(-2),
                RemoteStartResult = "Accepted",
                RemoteStartAcceptedAtUtc = accepted ? (sentAt ?? now.AddMinutes(-2)) : null
            };
        }

        public static Dictionary<string, ChargePointStatus> ReplaceChargePointStatuses(IDictionary<string, ChargePointStatus> nextValue)
        {
            var field = typeof(OCPPMiddleware).GetField("_chargePointStatusDict", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.NotNull(field);
            var existing = Assert.IsType<ConcurrentDictionary<string, ChargePointStatus>>(field.GetValue(null));
            var previous = existing.ToDictionary(entry => entry.Key, entry => entry.Value);
            foreach (var key in existing.Keys.ToList())
            {
                existing.TryRemove(key, out _);
            }

            foreach (var entry in nextValue)
            {
                existing[entry.Key] = entry.Value;
            }

            return previous;
        }

        public static void CompleteQueuedRequests(OCPPMiddleware middleware, string result)
        {
            var field = typeof(OCPPMiddleware).GetField("_requestQueue", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(field);
            var queue = Assert.IsAssignableFrom<System.Collections.IDictionary>(field.GetValue(middleware));
            foreach (var message in queue.Values.Cast<object>().OfType<OCPPMessage>())
            {
                message.TaskCompletionSource?.TrySetResult(result);
            }
        }

        public static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 4000)
        {
            var startedAt = DateTime.UtcNow;
            while ((DateTime.UtcNow - startedAt).TotalMilliseconds < timeoutMs)
            {
                if (predicate()) return;
                await Task.Delay(25);
            }

            Assert.True(predicate(), $"Condition was not met within {timeoutMs} ms.");
        }

        public static void TryDelete(string databasePath)
        {
            foreach (var suffix in new[] { string.Empty, "-wal", "-shm", "-journal" })
            {
                try { File.Delete(databasePath + suffix); } catch { }
            }
        }
    }

    /// <summary>
    /// Open socket of a fake charge point. Every frame the server sends is recorded; a RemoteStartTransaction
    /// is answered through <see cref="Answer"/> (default: Accepted) by completing the middleware's queued request.
    /// </summary>
    internal sealed class RecordingChargePointSocket : WebSocket
    {
        private readonly object _gate = new object();
        private readonly List<string> _frames = new List<string>();

        /// <summary>Set after construction: the middlewares whose request queues the answer completes.</summary>
        public List<OCPPMiddleware> Middlewares { get; } = new List<OCPPMiddleware>();

        /// <summary>Result JSON for the next RemoteStartTransaction; null leaves the request unanswered (timeout).</summary>
        public Func<string> Answer { get; set; } = () => "{\"status\":\"Accepted\"}";

        /// <summary>Runs while the request is outstanding, before it is answered.</summary>
        public Func<Task> BeforeAnswer { get; set; }

        public IReadOnlyList<string> Frames
        {
            get { lock (_gate) { return _frames.ToList(); } }
        }

        public int RemoteStartCount => Frames.Count(f => f.Contains("\"RemoteStartTransaction\""));

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string SubProtocol => null;
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() { }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            string frame = Encoding.UTF8.GetString(buffer.Array ?? Array.Empty<byte>(), buffer.Offset, buffer.Count);
            lock (_gate)
            {
                _frames.Add(frame);
            }

            if (!frame.Contains("\"RemoteStartTransaction\"")) return;

            if (BeforeAnswer != null) await BeforeAnswer();
            string answer = Answer?.Invoke();
            if (answer != null)
            {
                foreach (var middleware in Middlewares)
                {
                    RemoteStartRetryTestSupport.CompleteQueuedRequests(middleware, answer);
                }
            }
        }
    }

    /// <summary>Payment coordinator for the middleware under test: records the calls the retry tests care about.</summary>
    internal sealed class RetryNoopPaymentCoordinator : IPaymentCoordinator
    {
        public bool IsEnabled => false;
        public List<(Guid ReservationId, string Reason)> CancelIntentCalls { get; } = new List<(Guid, string)>();
        public List<int> StartedTransactionIds { get; } = new List<int>();

        public PaymentSessionResult CreateCheckoutSession(OCPPCoreContext dbContext, PaymentSessionRequest request) => throw new NotSupportedException();
        public PaymentConfirmationResult ConfirmReservation(OCPPCoreContext dbContext, Guid reservationId, string checkoutSessionId) => throw new NotSupportedException();
        public PaymentResumeResult ResumeReservation(OCPPCoreContext dbContext, Guid reservationId) => throw new NotSupportedException();
        public PaymentR1InvoiceResult RequestR1Invoice(OCPPCoreContext dbContext, PaymentR1InvoiceRequest request) => throw new NotSupportedException();
        public void CancelReservation(OCPPCoreContext dbContext, Guid reservationId, string reason) { }
        public void CancelPaymentIntentIfCancelable(OCPPCoreContext dbContext, ChargePaymentReservation reservation, string reason) =>
            CancelIntentCalls.Add((reservation.ReservationId, reason));
        public void MarkTransactionStarted(OCPPCoreContext dbContext, string chargePointId, int connectorId, string chargeTagId, int transactionId) =>
            StartedTransactionIds.Add(transactionId);
        public void CompleteReservation(OCPPCoreContext dbContext, Transaction transaction) { }
        public void HandleConnectorAvailable(OCPPCoreContext dbContext, string chargePointId, int connectorId, DateTime disconnectedAtUtc) { }
        public void HandleWebhookEvent(OCPPCoreContext dbContext, string payload, string signatureHeader) { }
    }
}
