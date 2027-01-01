using System;
using OCPP.Core.Database;

namespace OCPP.Core.Server.Payments.RemoteStartRetry
{
    /// <summary>
    /// Decides whether a start that waits for a re-plug may be sent without asking the payer. The server cannot tell
    /// whose vehicle is connected, so only a quick re-plug (normally the same person) starts on its own.
    /// </summary>
    public static class ReplugStartPolicy
    {
        /// <summary>
        /// True for a reservation that does not wait for a re-plug, or whose cable was unplugged at most
        /// <see cref="RemoteStartRetryOptions.ReplugAutoStartSeconds"/> ago. An unplug that was not seen is not enough.
        /// </summary>
        public static bool MayStartAutomatically(ChargePaymentReservation reservation, DateTime nowUtc, RemoteStartRetryOptions options)
        {
            if (reservation == null) return false;
            if (options == null || !options.Enabled || !reservation.AwaitingReplugAtUtc.HasValue) return true;
            if (!reservation.ReplugUnpluggedAtUtc.HasValue) return false;
            return nowUtc - reservation.ReplugUnpluggedAtUtc.Value <= TimeSpan.FromSeconds(Math.Max(0, options.ReplugAutoStartSeconds)) &&
                   options.ReplugAutoStartSeconds > 0;
        }

        /// <summary>
        /// True when the payer should be asked to confirm. After a failed re-send nothing changed at the connector
        /// until the cable is unplugged, so the payer is asked to re-plug instead.
        /// </summary>
        public static bool NeedsConfirmation(ChargePaymentReservation reservation, DateTime nowUtc, RemoteStartRetryOptions options)
        {
            if (reservation == null || MayStartAutomatically(reservation, nowUtc, options)) return false;
            bool failedRetry = reservation.RemoteStartResult?.StartsWith("Retry:", StringComparison.OrdinalIgnoreCase) == true;
            return reservation.ReplugUnpluggedAtUtc.HasValue || !failedRetry;
        }
    }
}
