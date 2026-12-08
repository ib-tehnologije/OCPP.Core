using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using OCPP.Core.Database;
using OCPP.Core.Server.Payments;
using OCPP.Core.Server.Payments.RemoteStartRetry;
using System;
using System.Linq;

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
    }
}
