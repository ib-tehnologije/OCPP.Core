using System;
using OCPP.Core.Database;

namespace OCPP.Core.Server.Payments.RemoteStartRetry
{
    /// <summary>
    /// Picks the hint the public status page shows while a paid start is under way.
    /// Values: <c>plug_cable</c>, <c>replug_cable</c>, <c>confirm_start</c>, <c>starting</c>, <c>start_stalled</c>, or null for no hint.
    /// </summary>
    public static class PublicStartHintResolver
    {
        public const string PlugCable = "plug_cable";
        public const string ReplugCable = "replug_cable";
        public const string ConfirmStart = "confirm_start";
        public const string Starting = "starting";
        public const string StartStalled = "start_stalled";

        /// <param name="reservation">The reservation to describe.</param>
        /// <param name="liveReplugFault">True while the connector's last status notification is a re-plug fault.</param>
        /// <param name="options">Retry options; the re-plug request is only shown while retrying is enabled.</param>
        /// <param name="confirmationNeeded">True when a cable is plugged in again but the payer has to confirm the start (see <see cref="ReplugStartPolicy"/>).</param>
        public static string Resolve(ChargePaymentReservation reservation, bool liveReplugFault, RemoteStartRetryOptions options, bool confirmationNeeded = false)
        {
            if (reservation == null) return null;
            if (reservation.TransactionId.HasValue) return null;

            bool authorized = string.Equals(reservation.Status, PaymentReservationStatus.Authorized, StringComparison.OrdinalIgnoreCase);
            bool startRequested = string.Equals(reservation.Status, PaymentReservationStatus.StartRequested, StringComparison.OrdinalIgnoreCase);
            if (!authorized && !startRequested) return null;

            bool enabled = options != null && options.Enabled;
            bool retriesRemain = enabled && reservation.RemoteStartRetryCount < options.EffectiveMaxRetries;
            bool awaitingReplug = reservation.AwaitingReplugAtUtc.HasValue;

            if (authorized)
            {
                if (awaitingReplug && enabled) return confirmationNeeded ? ConfirmStart : ReplugCable;
                return reservation.AwaitingPlug == true ? PlugCable : null;
            }

            if (awaitingReplug && enabled)
            {
                if (!retriesRemain) return StartStalled;
                return confirmationNeeded ? ConfirmStart : ReplugCable;
            }

            if (liveReplugFault && retriesRemain) return ReplugCable;
            return Starting;
        }
    }
}
