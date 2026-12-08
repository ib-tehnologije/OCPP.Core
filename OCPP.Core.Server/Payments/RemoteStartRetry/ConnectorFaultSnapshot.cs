using System;

namespace OCPP.Core.Server.Payments.RemoteStartRetry
{
    /// <summary>
    /// The fault details of the last StatusNotification of a connector (OCPP 1.6 errorCode, vendorErrorCode and
    /// info). Kept in memory only; OCPP 2.x notifications carry none of these, so no snapshot is taken for them.
    /// </summary>
    public sealed class ConnectorFaultSnapshot
    {
        public string ErrorCode { get; set; }
        public string VendorErrorCode { get; set; }
        public string Info { get; set; }
        public DateTimeOffset AtUtc { get; set; }

        public const int MaxDescriptionLength = 100;

        /// <summary>Short text for the reservation's <c>LastConnectorFault</c> column (at most 100 characters).</summary>
        public string Describe()
        {
            var parts = new System.Collections.Generic.List<string>();
            if (!string.IsNullOrWhiteSpace(ErrorCode)) parts.Add("error=" + ErrorCode.Trim());
            if (!string.IsNullOrWhiteSpace(VendorErrorCode)) parts.Add("vendorCode=" + VendorErrorCode.Trim());
            if (!string.IsNullOrWhiteSpace(Info)) parts.Add("info=" + Info.Trim());
            return Truncate(string.Join("; ", parts));
        }

        public static string Truncate(string value)
        {
            if (string.IsNullOrEmpty(value)) return value;
            return value.Length <= MaxDescriptionLength ? value : value.Substring(0, MaxDescriptionLength);
        }
    }
}
