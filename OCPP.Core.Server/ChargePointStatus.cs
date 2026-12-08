/*
 * OCPP.Core - https://github.com/dallmann-consulting/OCPP.Core
 * Copyright (C) 2020-2021 dallmann consulting GmbH.
 * All Rights Reserved.
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program.  If not, see <https://www.gnu.org/licenses/>.
 */

using System;
using System.Collections.Generic;
using System.Net.WebSockets;
using Newtonsoft.Json;
using OCPP.Core.Database;

namespace OCPP.Core.Server
{
    /// <summary>
    /// Encapsulates the data of a connected chargepoint in the server
    /// </summary>
    public class ChargePointStatus
    {
        private Dictionary<int, OnlineConnectorStatus> _onlineConnectors;

        public ChargePointStatus()
        {
        }

        public ChargePointStatus(ChargePoint chargePoint)
        {
            Id = chargePoint.ChargePointId;
            Name = chargePoint.Name;
        }

        /// <summary>
        /// ID of chargepoint
        /// </summary>
        [Newtonsoft.Json.JsonProperty("id")]
        public string Id { get; set; }

        /// <summary>
        /// Name of chargepoint
        /// </summary>
        [Newtonsoft.Json.JsonProperty("name")]
        public string Name { get; set; }

        /// <summary>
        /// OCPP protocol version
        /// </summary>
        [Newtonsoft.Json.JsonProperty("protocol")]
        public string Protocol { get; set; }

        /// <summary>
        /// Optional capability hint: whether the charger supports the Reservation profile.
        /// Populated from SupportedFeatureProfiles when available.
        /// </summary>
        public bool? SupportsReservationProfile { get; set; }

        /// <summary>
        /// Dictionary with online connectors
        /// </summary>
        public Dictionary<int, OnlineConnectorStatus> OnlineConnectors
        {
            get
            {
                if (_onlineConnectors == null)
                {
                    _onlineConnectors = new Dictionary<int, OnlineConnectorStatus>();
                }
                return _onlineConnectors;
            }
            set
            {
                _onlineConnectors = value;
            }
        }

        /// <summary>
        /// WebSocket for internal processing
        /// </summary>
        [JsonIgnore]
        public WebSocket WebSocket { get; set; }
    }

    /// <summary>
    /// Encapsulates details about online charge point connectors
    /// </summary>
    public class OnlineConnectorStatus
    {
        /// <summary>
        /// Status of charge connector
        /// </summary>
        public ConnectorStatusEnum Status { get; set; }

        /// <summary>
        /// Raw OCPP status or charging state as reported by the charger.
        /// </summary>
        public string OcppStatus { get; set; }

        /// <summary>
        /// Timestamp of the raw OCPP status or charging state.
        /// </summary>
        public DateTimeOffset? OcppStatusAtUtc { get; set; }

        /// <summary>
        /// Current charge rate in kW
        /// </summary>
        public double? ChargeRateKW { get; set; }

        /// <summary>
        /// Current meter value in kWh
        /// </summary>
        public double? MeterKWH { get; set; }

        /// <summary>
        /// Instantaneous current in ampere
        /// </summary>
        public double? CurrentImportA { get; set; }

        /// <summary>
        /// Timestamp from meter value
        /// </summary>
        public DateTimeOffset MeterValueDate { get; set; }

        /// <summary>
        /// StateOfCharges in percent
        /// </summary>
        public double? SoC { get; set; }

        /// <summary>
        /// Meter reading (kWh) when the current idle interval opened. Used to tell a real resume
        /// of charging from a status flap. In memory only.
        /// </summary>
        [JsonIgnore]
        public double? IdleIntervalMeterKwh { get; set; }

        /// <summary>
        /// Time of the first Charging status received while an idle interval is open and the meter
        /// has not moved yet. The interval is closed at this time once the meter confirms the resume.
        /// </summary>
        [JsonIgnore]
        public DateTimeOffset? IdleResumeCandidateAtUtc { get; set; }

        /// <summary>
        /// errorCode of the last OCPP 1.6 StatusNotification that reported fault details. In memory only.
        /// </summary>
        [JsonIgnore]
        public string LastErrorCode { get; set; }

        /// <summary>
        /// vendorErrorCode of the last StatusNotification that reported fault details. In memory only.
        /// </summary>
        [JsonIgnore]
        public string LastVendorErrorCode { get; set; }

        /// <summary>
        /// info text of the last StatusNotification that reported fault details. In memory only.
        /// </summary>
        [JsonIgnore]
        public string LastInfo { get; set; }

        /// <summary>
        /// Server time of the last StatusNotification that reported fault details. Null when the last one was clean.
        /// </summary>
        [JsonIgnore]
        public DateTimeOffset? LastFaultAtUtc { get; set; }

        /// <summary>Fault details of the last status notification, or null when it was clean.</summary>
        public OCPP.Core.Server.Payments.RemoteStartRetry.ConnectorFaultSnapshot GetFaultSnapshot()
        {
            if (!LastFaultAtUtc.HasValue) return null;
            return new OCPP.Core.Server.Payments.RemoteStartRetry.ConnectorFaultSnapshot
            {
                ErrorCode = LastErrorCode,
                VendorErrorCode = LastVendorErrorCode,
                Info = LastInfo,
                AtUtc = LastFaultAtUtc.Value
            };
        }
    }

    public enum ConnectorStatusEnum
    {
        [System.Runtime.Serialization.EnumMember(Value = @"")]
        Undefined = 0,

        [System.Runtime.Serialization.EnumMember(Value = @"Available")]
        Available = 1,

        [System.Runtime.Serialization.EnumMember(Value = @"Occupied")]
        Occupied = 2,

        [System.Runtime.Serialization.EnumMember(Value = @"Preparing")]
        Preparing = 5,

        [System.Runtime.Serialization.EnumMember(Value = @"Unavailable")]
        Unavailable = 3,

        [System.Runtime.Serialization.EnumMember(Value = @"Faulted")]
        Faulted = 4
    }
}
