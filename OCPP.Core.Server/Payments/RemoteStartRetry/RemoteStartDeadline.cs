using System;

namespace OCPP.Core.Server.Payments.RemoteStartRetry
{
    /// <summary>Start deadline arithmetic for re-plug grace and retries.</summary>
    public static class RemoteStartDeadline
    {
        /// <summary>
        /// <c>min(max(current, now + extend), authorizedAt + startWindow + maxExtension)</c>, never earlier than the
        /// current deadline. Without an authorization time there is no cap base and the deadline is left as it is.
        /// </summary>
        public static DateTime Extend(
            DateTime currentDeadlineUtc,
            DateTime nowUtc,
            TimeSpan extend,
            DateTime? authorizedAtUtc,
            TimeSpan startWindow,
            TimeSpan maxExtension)
        {
            if (!authorizedAtUtc.HasValue) return currentDeadlineUtc;

            var wanted = nowUtc + extend;
            var candidate = wanted > currentDeadlineUtc ? wanted : currentDeadlineUtc;
            var cap = authorizedAtUtc.Value + startWindow + maxExtension;
            var result = candidate < cap ? candidate : cap;
            return result > currentDeadlineUtc ? result : currentDeadlineUtc;
        }
    }
}
