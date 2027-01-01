/*
 * OCPP.Core - https://github.com/dallmann-consulting/OCPP.Core
 * Copyright (C) 2020-2025 dallmann consulting GmbH.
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

#nullable disable

namespace OCPP.Core.Database
{
    public partial class ChargePaymentReservation
    {
        public Guid ReservationId { get; set; }
        public string ChargePointId { get; set; }
        public int ConnectorId { get; set; }
        public string ChargeTagId { get; set; }
        public double MaxEnergyKwh { get; set; }
        public decimal PricePerKwh { get; set; }
        // Night energy tariff frozen at checkout; NightPricePerKwh is null when the station has no night tariff.
        public decimal? NightPricePerKwh { get; set; }
        public int? NightTariffStartMinute { get; set; }
        public int? NightTariffEndMinute { get; set; }
        public string NightTariffTimeZoneId { get; set; }
        public decimal UserSessionFee { get; set; }
        public decimal OwnerSessionFee { get; set; }
        public decimal OwnerCommissionPercent { get; set; }
        public decimal OwnerCommissionFixedPerKwh { get; set; }
        public long MaxAmountCents { get; set; }
        public decimal UsageFeePerMinute { get; set; }
        public int StartUsageFeeAfterMinutes { get; set; }
        public int MaxUsageFeeMinutes { get; set; }
        public int UsageFeeAnchorMinutes { get; set; } // 0 = from session start, 1 = from charging end
        public string Currency { get; set; }
        // Payment provider references. The column names predate provider selection: they hold the
        // checkout reference (Stripe Checkout Session id, Saferpay PaymentPage token) and the
        // authorization reference (Stripe PaymentIntent id, Saferpay Transaction id) of PaymentProvider.
        public string StripeCheckoutSessionId { get; set; }
        public string StripePaymentIntentId { get; set; }
        /// <summary>Payment provider that created this reservation. Rows created before provider tracking are Stripe.</summary>
        public string PaymentProvider { get; set; } = "Stripe";
        /// <summary>Payer e-mail reported by the payment provider at authorization (receipts, warnings, invoices).</summary>
        public string PayerEmail { get; set; }
        /// <summary>Payer name reported by the payment provider at authorization.</summary>
        public string PayerName { get; set; }
        /// <summary>When the payer accepted the general terms on the public start page (server time). Null when no acceptance was asked.</summary>
        public DateTime? TermsAcceptedAtUtc { get; set; }
        /// <summary>Version of the general terms the payer accepted, as configured in the public portal settings.</summary>
        public string TermsVersion { get; set; }
        public string Status { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public DateTime UpdatedAtUtc { get; set; }
        public DateTime? AuthorizedAtUtc { get; set; }
        public DateTime? CapturedAtUtc { get; set; }
        public int? TransactionId { get; set; }
        public long? CapturedAmountCents { get; set; }
        public double? ActualEnergyKwh { get; set; }
        public string LastError { get; set; }
        public string FailureCode { get; set; }
        public string FailureMessage { get; set; }
        /// <summary>Result code of the acquirer or card processor for a declined payment (e.g. "51"), when the provider reports one. For support; not shown to the payer.</summary>
        public string ProcessorResultCode { get; set; }
        /// <summary>Text of the acquirer or card processor that belongs to <see cref="ProcessorResultCode"/>.</summary>
        public string ProcessorResultMessage { get; set; }
        public string OcppIdTag { get; set; }
        public DateTime? StartDeadlineAtUtc { get; set; }
        public DateTime? RemoteStartSentAtUtc { get; set; }
        public string RemoteStartResult { get; set; }
        public DateTime? RemoteStartAcceptedAtUtc { get; set; }
        public DateTime? StartTransactionAtUtc { get; set; }
        public DateTime? StopTransactionAtUtc { get; set; }
        public DateTime? DisconnectedAtUtc { get; set; }
        public DateTime? LastOcppEventAtUtc { get; set; }
        public bool? AwaitingPlug { get; set; }
        public int? StartTransactionId { get; set; }
        public string InvoiceBuyerCountry { get; set; }
        public string InvoiceBuyerCompanyName { get; set; }
        public string InvoiceBuyerStreet { get; set; }
        public string InvoiceBuyerPostalCode { get; set; }
        public string InvoiceBuyerCity { get; set; }
        public string InvoiceBuyerEmail { get; set; }
        public string InvoiceBuyerTaxIdentifier { get; set; }
        public string InvoiceBuyerOriginalTaxIdentifier { get; set; }
        public string InvoiceBuyerNormalizedVatIdentifier { get; set; }
        public string InvoiceBuyerVatValidationStatus { get; set; }
        public string InvoiceBuyerVatVerificationStatus { get; set; }
        public DateTime? InvoiceBuyerVatVerificationCheckedAtUtc { get; set; }
        public string InvoiceBuyerVatVerificationReference { get; set; }
        public string InvoiceBuyerRegistrationNumber { get; set; }
        public bool? InvoiceBuyerIdentifierIsVatRegistration { get; set; }
        public DateTime? InvoiceBuyerConfirmedAtUtc { get; set; }
        // Set when the customer asked for an R1 invoice at start; buyer details may follow during charging.
        public DateTime? InvoiceR1RequestedAtUtc { get; set; }
        public string AuthorizationReleaseState { get; set; }
        public int AuthorizationReleaseAttemptCount { get; set; }
        public DateTime? AuthorizationReleaseLastAttemptAtUtc { get; set; }
        public DateTime? AuthorizationReleaseNextAttemptAtUtc { get; set; }
        public DateTime? AuthorizationReleasedAtUtc { get; set; }
        public string AuthorizationReleaseLastError { get; set; }
        /// <summary>Number of RemoteStartTransaction re-sends after the first accepted start (see RemoteStartRetry).</summary>
        public int RemoteStartRetryCount { get; set; }
        /// <summary>Set while an accepted start was apparently ignored by the charge point and a re-plug is expected.</summary>
        public DateTime? AwaitingReplugAtUtc { get; set; }
        /// <summary>First time the connector was seen without a cable while a re-plug was awaited; cleared with every start.</summary>
        public DateTime? ReplugUnpluggedAtUtc { get; set; }
        /// <summary>Short description of the connector fault that triggered the re-plug wait (diagnostic, max 100).</summary>
        public string LastConnectorFault { get; set; }
    }
}
