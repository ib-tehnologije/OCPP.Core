/*
 * OCPP.Core - https://github.com/dallmann-consulting/OCPP.Core
 */

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OCPP.Core.Database;
using OCPP.Core.Server.Payments.Providers;
using OCPP.Core.Server.Payments.Recovery;

namespace OCPP.Core.Server.Payments
{
    public interface IPaymentCoordinator
    {
        /// <summary>True when the default provider (<c>Payments:DefaultProvider</c>) is configured.</summary>
        bool IsEnabled { get; }

        /// <summary>
        /// True when payments can be processed at all (any registered provider is configured): reservations of
        /// every provider, and new checkouts on charge points whose own provider is configured. Gate payment API
        /// calls on this; the coordinator checks the provider of each charge point or reservation.
        /// </summary>
        bool IsOperational => IsEnabled;
        PaymentSessionResult CreateCheckoutSession(OCPPCoreContext dbContext, PaymentSessionRequest request);
        Task<PaymentSessionResult> CreateCheckoutSessionAsync(
            OCPPCoreContext dbContext,
            PaymentSessionRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult(CreateCheckoutSession(dbContext, request));
        PaymentConfirmationResult ConfirmReservation(OCPPCoreContext dbContext, Guid reservationId, string checkoutSessionId);
        PaymentResumeResult ResumeReservation(OCPPCoreContext dbContext, Guid reservationId);
        PaymentR1InvoiceResult RequestR1Invoice(OCPPCoreContext dbContext, PaymentR1InvoiceRequest request);
        Task<PaymentR1InvoiceResult> RequestR1InvoiceAsync(
            OCPPCoreContext dbContext,
            PaymentR1InvoiceRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult(RequestR1Invoice(dbContext, request));
        bool ReconcileR1BuyerMetadata(OCPPCoreContext dbContext, Guid reservationId) => false;
        void CancelReservation(OCPPCoreContext dbContext, Guid reservationId, string reason);
        void CancelPaymentIntentIfCancelable(OCPPCoreContext dbContext, ChargePaymentReservation reservation, string reason);
        PaymentAuthorizationReleaseResult ReconcileTerminalPaymentAuthorization(
            OCPPCoreContext dbContext,
            ChargePaymentReservation reservation,
            string trigger) =>
            new PaymentAuthorizationReleaseResult
            {
                Outcome = PaymentAuthorizationReleaseOutcome.SkippedNotEligible
            };
        void MarkTransactionStarted(OCPPCoreContext dbContext, string chargePointId, int connectorId, string chargeTagId, int transactionId);
        void CompleteReservation(OCPPCoreContext dbContext, Transaction transaction);
        FinancialRecoverySettlementDecision AssessTerminalSettlement(
            OCPPCoreContext dbContext,
            ChargePaymentReservation reservation,
            Transaction transaction) =>
            FinancialRecoverySettlementAssessor.Assess(reservation, transaction);
        void RecoverTerminalSettlement(
            OCPPCoreContext dbContext,
            ChargePaymentReservation reservation,
            Transaction transaction) =>
            CompleteReservation(dbContext, transaction);
        void HandleConnectorAvailable(OCPPCoreContext dbContext, string chargePointId, int connectorId, DateTime disconnectedAtUtc);
        void HandleWebhookEvent(OCPPCoreContext dbContext, string payload, string signatureHeader);

        /// <summary>
        /// Handles an inbound PSP notification routed by provider. Returns the HTTP status to answer and
        /// the reservations that the PSP verifiably authorized, so the caller can start charging them.
        /// </summary>
        Task<PaymentWebhookResult> HandleWebhookAsync(
            OCPPCoreContext dbContext,
            PaymentWebhookRequest request,
            CancellationToken cancellationToken)
        {
            string signature = null;
            request?.Headers?.TryGetValue("Stripe-Signature", out signature);
            HandleWebhookEvent(dbContext, request?.Body, signature);
            return Task.FromResult(new PaymentWebhookResult());
        }
    }

    public class PaymentWebhookResult
    {
        /// <summary>HTTP status for the PSP. 2xx acknowledges; non-2xx asks the PSP to retry.</summary>
        public int StatusCode { get; set; } = 200;

        /// <summary>Provider that handled the notification.</summary>
        public string Provider { get; set; }

        /// <summary>Reservations that are Authorized after verified processing and may be started now.</summary>
        public IReadOnlyList<Guid> AuthorizedReservationIds { get; set; } = Array.Empty<Guid>();
    }

    public class PaymentSessionRequest
    {
        public string ChargePointId { get; set; }
        public int ConnectorId { get; set; }
        public string ChargeTagId { get; set; }
        public string Origin { get; set; }
        public string ReturnBaseUrl { get; set; }

        // Optional payer e-mail collected before checkout (receipts, notifications). Stored on the reservation
        // and passed to the provider as the customer e-mail.
        public string PayerEmail { get; set; }

        // True when the payer ticked the general-terms checkbox on the public start page. The server records
        // the acceptance time and TermsVersion on the reservation.
        public bool TermsAccepted { get; set; }
        public string TermsVersion { get; set; }

        // Optional confirmed buyer info for company invoicing.
        public bool RequestR1Invoice { get; set; }
        public string BuyerCompanyName { get; set; }
        public string BuyerOib { get; set; }
        public string BuyerCountry { get; set; }
        public string BuyerStreet { get; set; }
        public string BuyerPostalCode { get; set; }
        public string BuyerCity { get; set; }
        public string BuyerEmail { get; set; }
        public string BuyerTaxIdentifier { get; set; }
        public string BuyerRegistrationNumber { get; set; }
        public bool BuyerIdentifierIsVatRegistration { get; set; }
        public bool BuyerDataConfirmed { get; set; }
    }

    public class PaymentSessionResult
    {
        public ChargePaymentReservation Reservation { get; set; }
        public string CheckoutUrl { get; set; }
    }

    public class PaymentConfirmRequest
    {
        public Guid ReservationId { get; set; }
        public string CheckoutSessionId { get; set; }
    }

    public class PaymentR1InvoiceRequest
    {
        public Guid ReservationId { get; set; }
        public string BuyerCompanyName { get; set; }
        public string BuyerOib { get; set; }
        public string BuyerCountry { get; set; }
        public string BuyerStreet { get; set; }
        public string BuyerPostalCode { get; set; }
        public string BuyerCity { get; set; }
        public string BuyerEmail { get; set; }
        public string BuyerTaxIdentifier { get; set; }
        public string BuyerRegistrationNumber { get; set; }
        public bool BuyerIdentifierIsVatRegistration { get; set; }
        public bool BuyerDataConfirmed { get; set; }
        public DateTime? BuyerDataVersion { get; set; }
    }

    public class PaymentR1InvoiceResult
    {
        public bool Success { get; set; }
        public string Status { get; set; }
        public string Error { get; set; }
        public string BuyerCompanyName { get; set; }
        public string BuyerOib { get; set; }
        public string BuyerCountry { get; set; }
        public string BuyerTaxIdentifier { get; set; }
        public DateTime? BuyerDataVersion { get; set; }
        public ChargePaymentReservation Reservation { get; set; }
    }

    public class PaymentCancelRequest
    {
        public Guid ReservationId { get; set; }
        public string Reason { get; set; }
    }

    public class PaymentStopRequest
    {
        public Guid ReservationId { get; set; }
    }

    public class PaymentConfirmStartRequest
    {
        public Guid ReservationId { get; set; }
    }

    public class PaymentConfirmationResult
    {
        public bool Success { get; set; }
        public string Status { get; set; }
        public string Error { get; set; }
        public ChargePaymentReservation Reservation { get; set; }
    }

    public class PaymentResumeResult
    {
        public bool Success { get; set; }
        public string Status { get; set; }
        public string Error { get; set; }
        public string CheckoutUrl { get; set; }
        public ChargePaymentReservation Reservation { get; set; }
    }

    public static class PaymentReservationStatus
    {
        public const string Pending = ChargePaymentReservationState.Pending;
        public const string Authorized = ChargePaymentReservationState.Authorized;
        public const string StartRequested = ChargePaymentReservationState.StartRequested;
        public const string StartRejected = ChargePaymentReservationState.StartRejected;
        public const string StartTimeout = ChargePaymentReservationState.StartTimeout;
        public const string Abandoned = ChargePaymentReservationState.Abandoned;
        public const string Charging = ChargePaymentReservationState.Charging;
        public const string WaitingForDisconnect = ChargePaymentReservationState.WaitingForDisconnect;
        public const string Completed = ChargePaymentReservationState.Completed;
        public const string Cancelled = ChargePaymentReservationState.Cancelled;
        public const string Failed = ChargePaymentReservationState.Failed;
        public const string ReviewRequired = ChargePaymentReservationState.ReviewRequired;

        public static readonly string[] InactiveStatuses = ChargePaymentReservationState.InactiveStatuses;
        public static readonly string[] ConnectorLockStatuses = ChargePaymentReservationState.ConnectorLockStatuses;

        public static bool IsActive(string status)
        {
            return ChargePaymentReservationState.IsActive(status);
        }

        public static bool IsCancelable(string status)
        {
            return ChargePaymentReservationState.IsCancelable(status);
        }

        public static bool IsTerminal(string status)
        {
            return ChargePaymentReservationState.IsTerminal(status);
        }

        public static bool LocksConnector(string status)
        {
            return ChargePaymentReservationState.LocksConnector(status);
        }
    }
}
