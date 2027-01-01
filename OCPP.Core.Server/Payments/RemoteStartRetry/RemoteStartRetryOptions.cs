using System;
using System.Collections.Generic;
using System.Linq;

namespace OCPP.Core.Server.Payments.RemoteStartRetry
{
    /// <summary>
    /// Rule that recognises a connector fault after which the charge point ignores an accepted remote start until
    /// the cable is plugged out and in again. All criteria given in one rule must match; any one rule is enough.
    /// </summary>
    public class ReplugFaultRule
    {
        /// <summary>
        /// Charge point vendor from the boot notification (case-insensitive). A longer vendor name that continues
        /// after a word boundary matches too ("Alfen" matches "Alfen BV"). Empty matches any vendor.
        /// </summary>
        public string Vendor { get; set; }

        /// <summary>Exact (case-insensitive) vendorErrorCode of the status notification.</summary>
        public string VendorErrorCode { get; set; }

        /// <summary>Case-insensitive text that the info field of the status notification contains.</summary>
        public string InfoContains { get; set; }
    }

    /// <summary>Bound from <c>Payments:RemoteStartRetry</c>. Retrying is off by default.</summary>
    public class RemoteStartRetryOptions
    {
        public const string SectionName = "Payments:RemoteStartRetry";

        /// <summary>Master switch for re-sending an accepted start after a re-plug and for deferring starts on a re-plug fault.</summary>
        public bool Enabled { get; set; } = false;

        /// <summary>Maximum number of re-sent remote starts per reservation.</summary>
        public int MaxRetries { get; set; } = 2;

        /// <summary>Minimum seconds between two remote starts of one reservation.</summary>
        public int MinIntervalSeconds { get; set; } = 20;

        /// <summary>Minutes the start deadline is moved ahead when a retry is sent.</summary>
        public int ExtendMinutes { get; set; } = 3;

        /// <summary>Total minutes the start deadline may exceed authorization time plus the start window.</summary>
        public int MaxExtensionMinutes { get; set; } = 6;

        /// <summary>Minutes the start deadline is kept ahead of now while a re-plug is awaited.</summary>
        public int ReplugGraceMinutes { get; set; } = 2;

        /// <summary>
        /// Seconds after the cable was unplugged within which a re-plug starts charging automatically. Later (or when
        /// the unplug was not seen) the payer has to confirm the start on the status page, because another vehicle may
        /// be connected by then. 0 always asks for the confirmation.
        /// </summary>
        public int ReplugAutoStartSeconds { get; set; } = 60;

        /// <summary>Do not send the first start while the connector reports a re-plug fault; wait for a clean Preparing.</summary>
        public bool DeferStartOnReplugFault { get; set; } = true;

        /// <summary>Overrides the default rules when set and not empty (arrays in configuration would append to defaults).</summary>
        public List<ReplugFaultRule> ReplugFaultRules { get; set; }

        public static IReadOnlyList<ReplugFaultRule> DefaultReplugFaultRules { get; } = new[]
        {
            new ReplugFaultRule { Vendor = "Alfen", VendorErrorCode = "304" },
            new ReplugFaultRule { Vendor = "Alfen", InfoContains = "Cable connected without tag" }
        };

        public IReadOnlyList<ReplugFaultRule> EffectiveReplugFaultRules =>
            ReplugFaultRules != null && ReplugFaultRules.Count > 0 ? ReplugFaultRules : DefaultReplugFaultRules;

        public int EffectiveMaxRetries => Math.Max(0, MaxRetries);
    }
}
