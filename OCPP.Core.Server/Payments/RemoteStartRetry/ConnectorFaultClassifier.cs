using System;
using System.Collections.Generic;

namespace OCPP.Core.Server.Payments.RemoteStartRetry
{
    /// <summary>Pure classification of status notifications that explain an ignored remote start.</summary>
    public static class ConnectorFaultClassifier
    {
        /// <summary>
        /// True when the fault matches a configured re-plug rule for the charge point's vendor. The vendor error code
        /// and the info text are both checked because the vendor error code was not always logged.
        /// </summary>
        public static bool IsReplugFault(
            string errorCode,
            string vendorErrorCode,
            string info,
            string vendor,
            IEnumerable<ReplugFaultRule> rules)
        {
            if (rules == null) return false;

            foreach (var rule in rules)
            {
                if (rule == null) continue;
                bool hasVendor = !string.IsNullOrWhiteSpace(rule.Vendor);
                bool hasCode = !string.IsNullOrWhiteSpace(rule.VendorErrorCode);
                bool hasInfo = !string.IsNullOrWhiteSpace(rule.InfoContains);
                if (!hasCode && !hasInfo) continue; // a rule without a fault criterion never matches

                if (hasVendor && !VendorMatches(rule.Vendor.Trim(), vendor?.Trim()))
                {
                    continue;
                }

                if (hasCode &&
                    !string.Equals(rule.VendorErrorCode.Trim(), vendorErrorCode?.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (hasInfo &&
                    (info == null || info.IndexOf(rule.InfoContains.Trim(), StringComparison.OrdinalIgnoreCase) < 0))
                {
                    continue;
                }

                return true;
            }

            return false;
        }

        /// <summary>
        /// Same vendor name, or a name that continues after a word boundary: charge points report their vendor with
        /// or without the legal form ("Alfen", "Alfen BV").
        /// </summary>
        private static bool VendorMatches(string ruleVendor, string vendor)
        {
            if (string.IsNullOrEmpty(vendor) || !vendor.StartsWith(ruleVendor, StringComparison.OrdinalIgnoreCase)) return false;
            return vendor.Length == ruleVendor.Length || !char.IsLetterOrDigit(vendor[ruleVendor.Length]);
        }

        /// <summary>
        /// Generic signal that a charge point which accepted a start did not start: the connector went Available,
        /// Faulted or Unavailable, or (outside Preparing and charging states) it reports an error or a vendor code.
        /// </summary>
        public static bool IsFaultAfterAccept(string rawStatus, string errorCode, string vendorErrorCode)
        {
            string status = rawStatus?.Trim();
            if (string.Equals(status, "Available", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(status, "Faulted", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(status, "Unavailable", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (string.Equals(status, "Preparing", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(status, "Charging", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            bool hasError = !string.IsNullOrWhiteSpace(errorCode) &&
                            !string.Equals(errorCode.Trim(), "NoError", StringComparison.OrdinalIgnoreCase);
            return hasError || !string.IsNullOrWhiteSpace(vendorErrorCode);
        }
    }
}
