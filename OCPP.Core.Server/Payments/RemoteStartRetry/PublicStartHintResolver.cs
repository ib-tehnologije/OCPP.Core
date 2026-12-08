using System;
using OCPP.Core.Database;

namespace OCPP.Core.Server.Payments.RemoteStartRetry
{
    /// <summary>
    /// Picks the hint the public status page shows while a paid start is under way.
    /// Values: <c>plug_cable</c>, <c>replug_cable</c>, <c>starting</c>, <c>start_stalled</c>, or null for no hint.
    /// </summary>
    public static class PublicStartHintResolver
    {
        public const string PlugCable = "plug_cable";
        public const string ReplugCable = "replug_cable";
        public const string Starting = "starting";
        public const string StartStalled = "start_stalled";

        /// <param name="reservation">The reservation to describe.</param>
        /// <param name="liveReplugFault">True while the connector's last status notification is a re-plug fault.</param>
        /// <param name="options">Retry options; the re-plug request is only shown while retrying is enabled.</param>
        public static string Resolve(ChargePaymentReservation reservation, bool liveReplugFault, RemoteStartRetryOptions options)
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
                if (awaitingReplug && enabled) return ReplugCable;
                return reservation.AwaitingPlug == true ? PlugCable : null;
            }

            if (awaitingReplug && enabled)
            {
                return retriesRemain ? ReplugCable : StartStalled;
            }

            if (liveReplugFault && retriesRemain) return ReplugCable;
            return Starting;
        }
    }
}
