using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OCPP.Core.Database;
using OCPP.Core.Server.Payments;
using OCPP.Core.Server.Payments.RemoteStartRetry;
using System;
using System.Linq;
using System.Net.WebSockets;
using System.Threading.Tasks;

namespace OCPP.Core.Server
{
    /// <summary>
    /// Handling of charge points that accept a remote start but ignore it (for example after a vendor fault that
    /// needs the cable to be plugged out and in again). See docs/features.md, "Remote start retry".
    /// </summary>
    public partial class OCPPMiddleware
    {
        private RemoteStartRetryOptions GetRemoteStartRetryOptions()
        {
            var options = new RemoteStartRetryOptions();
            _configuration?.GetSection(RemoteStartRetryOptions.SectionName).Bind(options);
            return options;
        }

        private static string GetChargePointVendor(OCPPCoreContext dbContext, string chargePointId)
        {
            try
            {
                return dbContext?.ChargePoints?.Find(chargePointId)?.ChargePointVendor;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>True when the connector's last status notification matches a configured re-plug fault rule.</summary>
        private bool IsReplugFault(OCPPCoreContext dbContext, string chargePointId, ConnectorFaultSnapshot fault, RemoteStartRetryOptions options)
        {
            if (fault == null) return false;
            return ConnectorFaultClassifier.IsReplugFault(
                fault.ErrorCode,
                fault.VendorErrorCode,
                fault.Info,
                GetChargePointVendor(dbContext, chargePointId),
                options.EffectiveReplugFaultRules);
        }

        /// <summary>True when the live (in memory) fault of the connector is a re-plug fault.</summary>
        private bool HasLiveReplugFault(OCPPCoreContext dbContext, string chargePointId, int connectorId, RemoteStartRetryOptions options)
        {
            if (!_chargePointStatusDict.TryGetValue(chargePointId, out var cpStatus) ||
                cpStatus?.OnlineConnectors == null ||
                !cpStatus.OnlineConnectors.TryGetValue(connectorId, out var online))
            {
                return false;
            }

            return IsReplugFault(dbContext, chargePointId, online.GetFaultSnapshot(), options);
        }

        /// <summary>
        /// Called synchronously for every connector StatusNotification, after the status was applied. Marks an
        /// accepted-but-unlinked start as waiting for a re-plug when the connector shows that the charge point
        /// did not start. <paramref name="faultSnapshot"/> is null for OCPP 2.x and for clean notifications.
        /// </summary>
        public void NotifyConnectorStartSignal(OCPPCoreContext dbContext, string chargePointId, int connectorId, string rawStatus, ConnectorFaultSnapshot faultSnapshot)
        {
            if (dbContext == null || string.IsNullOrWhiteSpace(chargePointId) || connectorId <= 0) return;

            try
            {
                var options = GetRemoteStartRetryOptions();
                bool replugFault = IsReplugFault(dbContext, chargePointId, faultSnapshot, options);
                MarkAwaitingReplug(dbContext, chargePointId, connectorId, rawStatus, faultSnapshot, replugFault);

                bool preparing = IsStatus(rawStatus, OcppConnectorStatus.Preparing);
                if (!options.Enabled || !preparing)
                {
                    return;
                }

                if (replugFault)
                {
                    // A reservation that already waits for the cable keeps waiting, now for a clean re-plug.
                    if (options.DeferStartOnReplugFault)
                    {
                        MarkAuthorizedAwaitingReplug(dbContext, chargePointId, connectorId, faultSnapshot, options);
                    }

                    return;
                }

                StartRetryInBackground(chargePointId, connectorId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "NotifyConnectorStartSignal => Failed cp={ChargePointId} connector={ConnectorId} status={Status}", chargePointId, connectorId, rawStatus);
            }
        }

        private void MarkAwaitingReplug(
            OCPPCoreContext dbContext,
            string chargePointId,
            int connectorId,
            string rawStatus,
            ConnectorFaultSnapshot faultSnapshot,
            bool replugFault)
        {
            bool signal = replugFault ||
                          ConnectorFaultClassifier.IsFaultAfterAccept(rawStatus, faultSnapshot?.ErrorCode, faultSnapshot?.VendorErrorCode);
            if (!signal) return;

            DateTime now = _utcNow();
            var flow = GetPaymentFlowOptions();
            var options = GetRemoteStartRetryOptions();
            var startWindow = TimeSpan.FromMinutes(Math.Max(1, flow.StartWindowMinutes));

            var candidates = dbContext.ChargePaymentReservations
                .Where(r =>
                    r.ChargePointId == chargePointId &&
                    r.ConnectorId == connectorId &&
                    r.Status == PaymentReservationStatus.StartRequested &&
                    r.TransactionId == null &&
                    r.RemoteStartAcceptedAtUtc != null &&
                    r.StartDeadlineAtUtc > now)
                .ToList();

            foreach (var reservation in candidates)
            {
                var entry = dbContext.Entry(reservation);
                entry.Reload();
                if (entry.State == EntityState.Detached ||
                    !string.Equals(reservation.Status, PaymentReservationStatus.StartRequested, StringComparison.OrdinalIgnoreCase) ||
                    reservation.TransactionId.HasValue ||
                    !reservation.RemoteStartAcceptedAtUtc.HasValue ||
                    !reservation.StartDeadlineAtUtc.HasValue ||
                    reservation.StartDeadlineAtUtc.Value <= now)
                {
                    continue;
                }

                DateTime observedDeadline = reservation.StartDeadlineAtUtc.Value;
                DateTime? observedAwaiting = reservation.AwaitingReplugAtUtc;
                string observedFault = reservation.LastConnectorFault;

                // The grace period only buys time for a retry; without retrying it would just hold the connector and
                // the payment longer, so the deadline is extended only while retrying is enabled.
                DateTime newDeadline = options.Enabled
                    ? RemoteStartDeadline.Extend(
                        observedDeadline,
                        now,
                        TimeSpan.FromMinutes(Math.Max(0, options.ReplugGraceMinutes)),
                        reservation.AuthorizedAtUtc,
                        startWindow,
                        TimeSpan.FromMinutes(Math.Max(0, options.MaxExtensionMinutes)))
                    : observedDeadline;

                // Keep the more informative fault text when this signal is only a status change.
                string description = faultSnapshot?.Describe();
                if (string.IsNullOrWhiteSpace(description))
                {
                    description = string.IsNullOrWhiteSpace(observedFault)
                        ? ConnectorFaultSnapshot.Truncate("status=" + rawStatus)
                        : observedFault;
                }

                if (observedAwaiting.HasValue && newDeadline == observedDeadline && description == observedFault)
                {
                    continue;
                }

                reservation.AwaitingReplugAtUtc = observedAwaiting ?? now;
                reservation.LastConnectorFault = description;
                reservation.StartDeadlineAtUtc = newDeadline;
                reservation.UpdatedAtUtc = now;

                bool committed = PaymentCoordinator.TryCommitReservationTransition(
                    dbContext,
                    reservation,
                    PaymentReservationStatus.StartRequested,
                    row => row.TransactionId == null &&
                           row.RemoteStartAcceptedAtUtc != null &&
                           row.StartDeadlineAtUtc > now &&
                           row.StartDeadlineAtUtc == observedDeadline &&
                           row.AwaitingReplugAtUtc == observedAwaiting);

                _logger.LogInformation(
                    "RemoteStartRetry => {Outcome} awaiting re-plug reservation={ReservationId} cp={ChargePointId} connector={ConnectorId} status={Status} fault={Fault} deadline={Deadline:u}",
                    committed ? "Marked" : "Lost race marking",
                    reservation.ReservationId,
                    chargePointId,
                    connectorId,
                    rawStatus,
                    description ?? "(none)",
                    committed ? newDeadline : reservation.StartDeadlineAtUtc);
            }
        }

        /// <summary>
        /// True when the connector is ready for the first remote start: <c>Preparing</c>, and (with retrying enabled and
        /// <c>DeferStartOnReplugFault</c>) without a re-plug fault. With retrying disabled this is
        /// <see cref="IsConnectorPreparing"/>.
        /// </summary>
        private bool IsConnectorReadyForStart(OCPPCoreContext dbContext, ChargePaymentReservation reservation, ChargePointStatus cpStatus, RemoteStartRetryOptions options)
        {
            if (!IsConnectorPreparing(dbContext, reservation, cpStatus))
            {
                return false;
            }

            if (options != null && options.Enabled && options.DeferStartOnReplugFault &&
                HasLiveReplugFault(dbContext, reservation.ChargePointId, reservation.ConnectorId, options))
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// Keeps an <c>Authorized</c> reservation unsent because the connector shows a re-plug fault: it waits for the
        /// cable (<c>AwaitingPlug</c>), marked as waiting for a re-plug so the status page can say so. The next clean
        /// <c>Preparing</c> notification starts it through the normal awaiting-plug claim.
        /// </summary>
        private (string Status, string Reason) DeferStartForReplug(OCPPCoreContext dbContext, ChargePaymentReservation reservation, RemoteStartRetryOptions options, string caller)
        {
            DateTime now = _utcNow();
            var flow = GetPaymentFlowOptions();
            reservation.AwaitingPlug = true;
            reservation.AwaitingReplugAtUtc ??= now;
            reservation.UpdatedAtUtc = now;
            if (reservation.StartDeadlineAtUtc.HasValue)
            {
                reservation.StartDeadlineAtUtc = RemoteStartDeadline.Extend(
                    reservation.StartDeadlineAtUtc.Value,
                    now,
                    TimeSpan.FromMinutes(Math.Max(0, options.ReplugGraceMinutes)),
                    reservation.AuthorizedAtUtc,
                    TimeSpan.FromMinutes(Math.Max(1, flow.StartWindowMinutes)),
                    TimeSpan.FromMinutes(Math.Max(0, options.MaxExtensionMinutes)));
            }

            var snapshot = _chargePointStatusDict.TryGetValue(reservation.ChargePointId, out var cpStatus) &&
                           cpStatus?.OnlineConnectors != null &&
                           cpStatus.OnlineConnectors.TryGetValue(reservation.ConnectorId, out var online)
                ? online.GetFaultSnapshot()
                : null;
            string description = snapshot?.Describe();
            if (!string.IsNullOrWhiteSpace(description))
            {
                reservation.LastConnectorFault = description;
            }

            dbContext.SaveChanges();

            _logger.LogInformation(
                "RemoteStartRetry => Deferring start on re-plug fault reservation={ReservationId} cp={ChargePointId} connector={ConnectorId} fault={Fault} caller={Caller}",
                reservation.ReservationId,
                reservation.ChargePointId,
                reservation.ConnectorId,
                reservation.LastConnectorFault ?? "(none)",
                caller);

            return (reservation.Status ?? PaymentReservationStatus.Authorized, "AwaitingReplug");
        }

        private void MarkAuthorizedAwaitingReplug(OCPPCoreContext dbContext, string chargePointId, int connectorId, ConnectorFaultSnapshot fault, RemoteStartRetryOptions options)
        {
            DateTime now = _utcNow();
            var flow = GetPaymentFlowOptions();
            var candidates = dbContext.ChargePaymentReservations
                .Where(r =>
                    r.ChargePointId == chargePointId &&
                    r.ConnectorId == connectorId &&
                    r.Status == PaymentReservationStatus.Authorized &&
                    r.AwaitingPlug == true &&
                    r.AwaitingReplugAtUtc == null &&
                    r.TransactionId == null &&
                    (r.StartDeadlineAtUtc == null || r.StartDeadlineAtUtc > now))
                .ToList();

            foreach (var reservation in candidates)
            {
                var entry = dbContext.Entry(reservation);
                entry.Reload();
                if (entry.State == EntityState.Detached ||
                    !string.Equals(reservation.Status, PaymentReservationStatus.Authorized, StringComparison.OrdinalIgnoreCase) ||
                    reservation.AwaitingReplugAtUtc.HasValue ||
                    reservation.TransactionId.HasValue)
                {
                    continue;
                }

                DateTime? observedDeadline = reservation.StartDeadlineAtUtc;
                reservation.AwaitingReplugAtUtc = now;
                reservation.LastConnectorFault = fault?.Describe();
                reservation.UpdatedAtUtc = now;
                if (observedDeadline.HasValue)
                {
                    reservation.StartDeadlineAtUtc = RemoteStartDeadline.Extend(
                        observedDeadline.Value,
                        now,
                        TimeSpan.FromMinutes(Math.Max(0, options.ReplugGraceMinutes)),
                        reservation.AuthorizedAtUtc,
                        TimeSpan.FromMinutes(Math.Max(1, flow.StartWindowMinutes)),
                        TimeSpan.FromMinutes(Math.Max(0, options.MaxExtensionMinutes)));
                }

                PaymentCoordinator.TryCommitReservationTransition(
                    dbContext,
                    reservation,
                    PaymentReservationStatus.Authorized,
                    row => row.TransactionId == null &&
                           row.AwaitingPlug == true &&
                           row.AwaitingReplugAtUtc == null &&
                           row.StartDeadlineAtUtc == observedDeadline);
            }
        }

        private void StartRetryInBackground(string chargePointId, int connectorId)
        {
            if (_scopeFactory == null) return;

            // Fire-and-forget: MUST NOT block the WebSocket receive loop. The charger's answer to the remote start
            // arrives on the same socket, so waiting for it here would deadlock until the timeout.
            _ = Task.Run(async () =>
            {
                try
                {
                    await TryRetryRemoteStartAsync(chargePointId, connectorId, "Preparing");
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "RemoteStartRetry => Failed cp={ChargePointId} connector={ConnectorId}", chargePointId, connectorId);
                }
            });
        }

        /// <summary>
        /// Re-sends the remote start of a reservation whose accepted start the charger ignored (see
        /// <see cref="MarkAwaitingReplug"/>) after the cable was plugged back in. Works on the same connector only.
        /// A rejected or unanswered retry never ends the reservation or cancels its hold; the start deadline decides.
        /// Returns a short reason for logs and tests.
        /// </summary>
        internal async Task<string> TryRetryRemoteStartAsync(string chargePointId, int connectorId, string trigger)
        {
            var options = GetRemoteStartRetryOptions();
            if (!options.Enabled) return "Disabled";
            if (_scopeFactory == null) return "NoScope";

            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OCPPCoreContext>();

            DateTime now = _utcNow();
            int maxRetries = options.EffectiveMaxRetries;
            var candidate = await db.ChargePaymentReservations
                .Where(r =>
                    r.ChargePointId == chargePointId &&
                    r.ConnectorId == connectorId &&
                    r.Status == PaymentReservationStatus.StartRequested &&
                    r.TransactionId == null &&
                    r.AwaitingReplugAtUtc != null &&
                    r.RemoteStartRetryCount < maxRetries &&
                    r.StartDeadlineAtUtc > now)
                .OrderByDescending(r => r.CreatedAtUtc)
                .FirstOrDefaultAsync();
            if (candidate == null) return "NoCandidate";

            if (candidate.RemoteStartSentAtUtc.HasValue &&
                candidate.RemoteStartSentAtUtc.Value > now.AddSeconds(-Math.Max(0, options.MinIntervalSeconds)))
            {
                _logger.LogInformation("RemoteStartRetry => Too soon after the last remote start reservation={ReservationId} sentAt={SentAt:u}", candidate.ReservationId, candidate.RemoteStartSentAtUtc);
                return "TooSoon";
            }

            if (string.Equals(candidate.RemoteStartResult, "Retry:Timeout", StringComparison.OrdinalIgnoreCase) &&
                IsWithinRemoteStartWindow(candidate, now))
            {
                _logger.LogInformation("RemoteStartRetry => Charger may still answer the earlier retry reservation={ReservationId}", candidate.ReservationId);
                return "RecentRemoteStart";
            }

            if (!_remoteStartsInFlight.TryAdd(candidate.ReservationId, 0))
            {
                return "StartInProgress";
            }

            try
            {
                return await RetryRemoteStartCoreAsync(db, candidate, options, trigger);
            }
            finally
            {
                _remoteStartsInFlight.TryRemove(candidate.ReservationId, out _);
            }
        }

        private async Task<string> RetryRemoteStartCoreAsync(OCPPCoreContext db, ChargePaymentReservation reservation, RemoteStartRetryOptions options, string trigger)
        {
            _chargePointStatusDict.TryGetValue(reservation.ChargePointId, out var cpStatus);
            if (cpStatus?.WebSocket == null || cpStatus.WebSocket.State != WebSocketState.Open)
            {
                return "Offline";
            }

            var startability = GetConnectorStartability(db, reservation.ChargePointId, reservation.ConnectorId, cpStatus, reservation.ReservationId);
            if (!startability.Startable)
            {
                _logger.LogInformation("RemoteStartRetry => Not startable reason={Reason} reservation={ReservationId}", startability.Reason, reservation.ReservationId);
                return "NotStartable:" + startability.Reason;
            }

            string idTag = ResolveRemoteStartIdTag(reservation, cpStatus.Protocol);
            if (string.IsNullOrWhiteSpace(idTag))
            {
                return "MissingIdTag";
            }

            DateTime now = _utcNow();
            var flow = GetPaymentFlowOptions();
            int observedCount = reservation.RemoteStartRetryCount;
            string fault = reservation.LastConnectorFault;
            reservation.RemoteStartRetryCount = observedCount + 1;
            reservation.AwaitingReplugAtUtc = null;
            reservation.RemoteStartSentAtUtc = now;
            reservation.StartDeadlineAtUtc = RemoteStartDeadline.Extend(
                reservation.StartDeadlineAtUtc ?? now,
                now,
                TimeSpan.FromMinutes(Math.Max(0, options.ExtendMinutes)),
                reservation.AuthorizedAtUtc,
                TimeSpan.FromMinutes(Math.Max(1, flow.StartWindowMinutes)),
                TimeSpan.FromMinutes(Math.Max(0, options.MaxExtensionMinutes)));
            reservation.UpdatedAtUtc = now;

            // The claim: only one caller (this or another server process, or a late StartTransaction) moves the row on.
            if (!PaymentCoordinator.TryCommitReservationTransition(
                    db,
                    reservation,
                    PaymentReservationStatus.StartRequested,
                    row => row.RemoteStartRetryCount == observedCount &&
                           row.TransactionId == null &&
                           row.StartDeadlineAtUtc > now &&
                           row.AwaitingReplugAtUtc != null))
            {
                _logger.LogInformation("RemoteStartRetry => Claim lost reservation={ReservationId} status={Status}", reservation.ReservationId, reservation.Status);
                return "ClaimLost";
            }

            int attempt = reservation.RemoteStartRetryCount;
            string result;
            try
            {
                if (!string.IsNullOrWhiteSpace(reservation.OcppIdTag))
                {
                    EnsureChargeTagExists(db, reservation.OcppIdTag);
                }

                string apiResult = await ExecuteRemoteStartAsync(cpStatus, db, reservation.ConnectorId.ToString(), idTag);
                result = ExtractStatusFromApiResult(apiResult) ?? "NoResult";
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "RemoteStartRetry => Send failed reservation={ReservationId}", reservation.ReservationId);
                result = "Error";
            }

            DateTime resultAt = _utcNow();
            bool accepted = string.Equals(result, "Accepted", StringComparison.OrdinalIgnoreCase);
            if (accepted)
            {
                reservation.RemoteStartResult = "Accepted";
                reservation.RemoteStartAcceptedAtUtc = resultAt;
            }
            else
            {
                reservation.RemoteStartResult = "Retry:" + result;
                reservation.LastError = $"Remote start retry result: {result}";
                // Kept marked even when the retries are used up, so the status page can report the stall.
                reservation.AwaitingReplugAtUtc = resultAt;
            }

            reservation.RemoteStartSentAtUtc = resultAt;
            reservation.UpdatedAtUtc = resultAt;

            bool persisted = PaymentCoordinator.TryCommitReservationTransition(
                db,
                reservation,
                PaymentReservationStatus.StartRequested,
                row => row.TransactionId == null);
            if (!persisted)
            {
                _logger.LogInformation(
                    "RemoteStartRetry => Result not stored, the reservation moved on reservation={ReservationId} status={Status} tx={TransactionId} result={Result}",
                    reservation.ReservationId,
                    reservation.Status,
                    reservation.TransactionId,
                    result);
            }

            string logResult = $"reservation={reservation.ReservationId};attempt={attempt}/{options.EffectiveMaxRetries};reason={trigger};fault={fault ?? "-"};result={result}";
            _logger.LogInformation("RemoteStartRetry => {Details} stored={Stored}", logResult, persisted);
            try
            {
                db.MessageLogs.Add(new MessageLog
                {
                    LogTime = resultAt,
                    ChargePointId = reservation.ChargePointId,
                    ConnectorId = reservation.ConnectorId,
                    Message = "RemoteStartRetry",
                    Result = logResult
                });
                db.SaveChanges();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "RemoteStartRetry => Could not write the message log reservation={ReservationId}", reservation.ReservationId);
            }

            return accepted ? "Accepted" : result;
        }
    }
}
