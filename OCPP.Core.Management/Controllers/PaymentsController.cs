using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Localization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OCPP.Core.Database;
using OCPP.Core.Management.Helpers;
using OCPP.Core.Management.Models;

namespace OCPP.Core.Management.Controllers
{
    [AllowAnonymous]
    public class PaymentsController : BaseController
    {
        private readonly IStringLocalizer<PaymentsController> _localizer;

        public PaymentsController(
            IUserManager userManager,
            IStringLocalizer<PaymentsController> localizer,
            ILoggerFactory loggerFactory,
            IConfiguration config,
            OCPPCoreContext dbContext) : base(userManager, loggerFactory, config, dbContext)
        {
            _localizer = localizer;
            Logger = loggerFactory.CreateLogger<PaymentsController>();
        }

        /// <summary>
        /// Payer return target for every payment provider. Stripe substitutes its checkout session id into
        /// <paramref name="session_id"/>; providers that append nothing to the return URL (for example Saferpay)
        /// omit it, and the server re-checks the payment with the provider that created the reservation.
        /// </summary>
        public async Task<IActionResult> Success(Guid reservationId, string session_id, string origin)
        {
            if (reservationId == Guid.Empty)
            {
                ClearRecoveryCookie();
                return View("Result", BuildResult("Error", L("PaymentMissingData", "Missing payment session information.")));
            }

            var apiResult = await PostAsync("Payments/Confirm", new ConfirmPayload
            {
                ReservationId = reservationId,
                CheckoutSessionId = string.IsNullOrWhiteSpace(session_id) ? null : session_id.Trim()
            });

            string status = ExtractStatus(apiResult.Payload);

            if (!apiResult.Success && IsPaymentStillPending(status))
            {
                // The server is already checking this payment (a reloaded or repeated return within its throttle
                // interval). The outcome is not known yet, so the recovery cookie is kept: if the payment never
                // completes, the start page can still resume or cancel it.
                if (IsPublicOrigin(origin))
                {
                    return RedirectToAction(nameof(Status), new { reservationId, origin });
                }

                var pendingModel = BuildResult(status, MapStatusToMessage(status, apiResult.Payload));
                pendingModel.ReservationId = reservationId;
                pendingModel.Origin = origin;
                pendingModel.ReturnUrl = GetReturnUrl(origin);
                return View(GetViewName(origin), pendingModel);
            }

            // While the reservation is active (paid, starting or charging) the recovery cookie stays: a payer who
            // opens the start page again for the same connector is sent back to this reservation's status page
            // instead of being told the connector is busy.
            ClearRecoveryCookieUnlessActive(status);

            if (!apiResult.Success)
            {
                // Providers with a single return URL (Saferpay) also send aborted and declined payments
                // here, so public payers must get the public result page, as Cancel does.
                if (!string.IsNullOrWhiteSpace(status))
                {
                    string statusMessage = MapStatusToMessage(status, apiResult.Payload);
                    var statusModel = BuildResult(status, statusMessage);
                    statusModel.ReservationId = reservationId;
                    statusModel.Origin = origin;
                    statusModel.ReturnUrl = GetReturnUrl(origin);
                    return View(GetViewName(origin), statusModel);
                }

                string payloadMessage = ExtractMessage(apiResult.Payload);
                string errorMessage = !string.IsNullOrWhiteSpace(payloadMessage)
                    ? payloadMessage
                    : (!string.IsNullOrWhiteSpace(apiResult.ErrorMessage)
                        ? apiResult.ErrorMessage
                        : L("StartTransactionError", "Unable to start the transaction."));

                var errorModel = BuildResult("Error", errorMessage);
                errorModel.Origin = origin;
                errorModel.ReturnUrl = GetReturnUrl(origin);
                return View(GetViewName(origin), errorModel);
            }

            string message = MapStatusToMessage(status, apiResult.Payload);

            var model = BuildResult(status ?? "Error", message);
            model.ReservationId = reservationId;
            model.Origin = origin;
            model.ReturnUrl = GetReturnUrl(origin);

            // After payment, show live status page so the driver can track start/charging.
            if (!string.IsNullOrWhiteSpace(origin) && string.Equals(origin, "public", StringComparison.OrdinalIgnoreCase) && apiResult.Success)
            {
                return RedirectToAction(nameof(Status), new { reservationId, origin });
            }

            return View(GetViewName(origin), model);
        }

        public async Task<IActionResult> Cancel(Guid reservationId, string origin)
        {
            if (reservationId == Guid.Empty)
            {
                ClearRecoveryCookie();
                return View(GetViewName(origin), BuildCancelledResult(origin));
            }

            var apiResult = await PostAsync("Payments/Cancel", new CancelPayload
            {
                ReservationId = reservationId,
                Reason = "checkout_cancelled"
            });

            // The server answers with the reservation status after the cancel. Only a cancel it applied is reported
            // as cancelled: the payment may have completed meanwhile, or been captured at checkout and need a refund.
            string status = ExtractStatus(apiResult.Payload);
            if (ExtractBool(apiResult.Payload, "cancellationApplied") ||
                string.Equals(status, ChargePaymentReservationState.Cancelled, StringComparison.OrdinalIgnoreCase))
            {
                ClearRecoveryCookie();
                var cancelled = BuildCancelledResult(origin);
                cancelled.ReservationId = reservationId;
                return View(GetViewName(origin), cancelled);
            }

            if (string.IsNullOrWhiteSpace(status) || IsPaymentStillPending(status))
            {
                // No usable answer, or the reservation is still pending: keep the recovery cookie, so the start page
                // can still resume or cancel it.
                Logger.LogWarning("Payments/Cancel => Cancel not confirmed by the server reservation={ReservationId} status={Status} error={Error}",
                    reservationId,
                    status ?? "(none)",
                    apiResult.ErrorMessage ?? "(none)");
                var unknown = BuildResult("Error", L("PaymentCancelUnknown", "Something went wrong."));
                unknown.ReservationId = reservationId;
                unknown.Origin = origin;
                unknown.ReturnUrl = GetReturnUrl(origin);
                return View(GetViewName(origin), unknown);
            }

            ClearRecoveryCookieUnlessActive(status);

            if (IsPublicOrigin(origin) && IsActiveSessionStatus(status))
            {
                // The payment went through before the cancel: the live status page shows the session and offers stop.
                return RedirectToAction(nameof(Status), new { reservationId, origin });
            }

            var model = BuildResult(status, MapCancelStatusToMessage(status, apiResult.Payload));
            model.ReservationId = reservationId;
            model.Origin = origin;
            model.ReturnUrl = GetReturnUrl(origin);
            return View(GetViewName(origin), model);
        }

        private PaymentResultViewModel BuildCancelledResult(string origin)
        {
            var model = BuildResult(ChargePaymentReservationState.Cancelled, L("PaymentCancelled", "Payment cancelled."));
            model.Origin = origin;
            model.ReturnUrl = GetReturnUrl(origin);
            return model;
        }

        private string MapCancelStatusToMessage(string status, string payload)
        {
            if (string.Equals(status, ChargePaymentReservationState.Charging, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(status, ChargePaymentReservationState.WaitingForDisconnect, StringComparison.OrdinalIgnoreCase))
            {
                return L("PaymentCancelSessionStarted", "The charging session has already started and was not cancelled.");
            }

            return MapStatusToMessage(status, payload, L("PaymentCancelNotPossible", "This session can no longer be cancelled."));
        }

        private static bool IsPublicOrigin(string origin) =>
            !string.IsNullOrWhiteSpace(origin) && string.Equals(origin, "public", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The throttled confirm answer (<c>Pending</c>) or a reservation that is still waiting for its payment
        /// (<c>PendingPayment</c>): the payment outcome is not known yet.
        /// </summary>
        private static bool IsPaymentStillPending(string status) =>
            string.Equals(status, "Pending", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(status, ChargePaymentReservationState.Pending, StringComparison.OrdinalIgnoreCase);

        private static bool IsActiveSessionStatus(string status) =>
            string.Equals(status, ChargePaymentReservationState.Authorized, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(status, ChargePaymentReservationState.StartRequested, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(status, ChargePaymentReservationState.Charging, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(status, ChargePaymentReservationState.WaitingForDisconnect, StringComparison.OrdinalIgnoreCase);

        private PaymentResultViewModel BuildResult(string status, string message)
        {
            return new PaymentResultViewModel
            {
                Status = status,
                Message = message,
                Success = string.Equals(status, "Accepted", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(status, "Authorized", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(status, "StartRequested", StringComparison.OrdinalIgnoreCase)
            };
        }

        /// <summary>
        /// Local mock checkout shared by the mock payment providers. The Stripe mock passes its checkout
        /// session id as <paramref name="session_id"/>; mocks of providers without a session id omit it and
        /// may name themselves through <paramref name="provider"/>.
        /// </summary>
        [HttpGet]
        public IActionResult MockCheckout(Guid reservationId, string session_id, string successUrl, string cancelUrl, string provider = null)
        {
            if (reservationId == Guid.Empty || string.IsNullOrWhiteSpace(successUrl))
            {
                return View("Result", BuildResult("Error", "Missing mock checkout parameters."));
            }

            // The page is anonymous and renders both URLs as link targets, so a javascript:, data: or other
            // scheme would run in this origin when clicked. Accept relative and absolute http(s) URLs only.
            if (!IsSafeMockReturnUrl(successUrl) ||
                (!string.IsNullOrWhiteSpace(cancelUrl) && !IsSafeMockReturnUrl(cancelUrl)))
            {
                Logger.LogWarning("Payments/MockCheckout => Rejected unsafe return URL reservation={ReservationId}", reservationId);
                var invalid = View("Result", BuildResult("Error", "Invalid mock checkout return URL."));
                invalid.StatusCode = StatusCodes.Status400BadRequest;
                return invalid;
            }

            return View(new MockCheckoutViewModel
            {
                ReservationId = reservationId,
                SessionId = string.IsNullOrWhiteSpace(session_id) ? null : session_id,
                ProviderName = NormalizeMockProviderName(provider),
                SuccessUrl = successUrl,
                CancelUrl = cancelUrl
            });
        }

        /// <summary>
        /// True for a relative URL (path, query or fragment, no scheme) or an absolute <c>http</c>/<c>https</c> URL.
        /// Rejects every other scheme (<c>javascript:</c>, <c>data:</c>, ...), protocol-relative <c>//host</c>
        /// references, backslashes and control or whitespace characters, which browsers may reinterpret.
        /// </summary>
        private static bool IsSafeMockReturnUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return false;
            }

            foreach (char c in url)
            {
                if (char.IsControl(c) || char.IsWhiteSpace(c) || c == '\\')
                {
                    return false;
                }
            }

            if (url.StartsWith("//", StringComparison.Ordinal))
            {
                return false;
            }

            // A relative reference has no scheme: no ':' before the first '/', '?' or '#' (RFC 3986, 4.2).
            int colon = url.IndexOf(':');
            int delimiter = url.IndexOfAny(new[] { '/', '?', '#' });
            if (colon < 0 || (delimiter >= 0 && delimiter < colon))
            {
                return true;
            }

            return Uri.TryCreate(url, UriKind.Absolute, out var absolute) &&
                   (string.Equals(absolute.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(absolute.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) &&
                   url.StartsWith(absolute.Scheme + "://", StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeMockProviderName(string provider)
        {
            if (string.IsNullOrWhiteSpace(provider))
            {
                return null;
            }

            string trimmed = provider.Trim();
            if (trimmed.Length > 32 || !trimmed.All(c => char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_' || c == '.'))
            {
                return null;
            }

            return trimmed;
        }

        [HttpGet]
        public async Task<IActionResult> Status(Guid reservationId, string origin)
        {
            if (reservationId == Guid.Empty)
            {
                ClearRecoveryCookie();
                return View(GetViewName(origin), BuildResult("Error", "Missing reservation id."));
            }

            var statusResult = await GetAsync($"Payments/Status?reservationId={reservationId}");
            string reservationStatus = ExtractStatus(statusResult.Payload);
            if (!IsPaymentStillPending(reservationStatus))
            {
                // While the payment is still pending (for example after a throttled return), the start page needs the
                // recovery cookie to resume or cancel the checkout; while the reservation is active it sends the payer
                // back here.
                ClearRecoveryCookieUnlessActive(reservationStatus);
            }
            var model = new PaymentStatusViewModel
            {
                ReservationId = reservationId,
                Origin = origin,
                ApiPayload = statusResult.Payload,
                ApiSuccess = statusResult.Success,
                ApiError = statusResult.ErrorMessage,
                ServerApiUrl = Config.GetValue<string>("ServerApiUrl")
            };

            return View(string.Equals(origin, "public", StringComparison.OrdinalIgnoreCase) ? "PublicStatus" : "Status", model);
        }

        [HttpGet]
        public async Task<IActionResult> StatusData(Guid reservationId)
        {
            Response.Headers.CacheControl = "no-store";

            if (reservationId == Guid.Empty)
            {
                Response.StatusCode = (int)System.Net.HttpStatusCode.BadRequest;
                return Content("{\"status\":\"Error\",\"message\":\"reservationId required\"}", "application/json");
            }

            var statusResult = await GetAsync($"Payments/Status?reservationId={reservationId}");
            if (statusResult.Success)
            {
                return Content(statusResult.Payload ?? "{}", "application/json");
            }

            Response.StatusCode = (int)System.Net.HttpStatusCode.BadGateway;
            if (!string.IsNullOrWhiteSpace(statusResult.Payload))
            {
                return Content(statusResult.Payload, "application/json");
            }

            var safeMessage = string.IsNullOrWhiteSpace(statusResult.ErrorMessage)
                ? "Upstream status unavailable."
                : statusResult.ErrorMessage;
            return Content($"{{\"status\":\"Error\",\"message\":\"{safeMessage}\"}}", "application/json");
        }

        [HttpPost]
        [AllowAnonymous]
        public async Task<IActionResult> Stop([FromBody] StopPayload request)
        {
            if (request == null || request.ReservationId == Guid.Empty)
            {
                Response.StatusCode = (int)System.Net.HttpStatusCode.BadRequest;
                return Content("{\"status\":\"Error\",\"message\":\"reservationId required\"}", "application/json");
            }

            var stopResult = await PostAsync("Payments/Stop", new
            {
                reservationId = request.ReservationId
            });

            if (stopResult.Success)
            {
                if (!IsJsonObjectPayload(stopResult.Payload))
                {
                    Response.StatusCode = (int)System.Net.HttpStatusCode.BadGateway;
                    return Content("{\"status\":\"Error\",\"message\":\"Unexpected upstream stop response.\"}", "application/json");
                }

                return Content(stopResult.Payload ?? "{}", "application/json");
            }

            if (IsJsonObjectPayload(stopResult.Payload))
            {
                Response.StatusCode = ExtractStatus(stopResult.Payload) == "NotFound"
                    ? (int)System.Net.HttpStatusCode.NotFound
                    : (int)System.Net.HttpStatusCode.BadGateway;
                return Content(stopResult.Payload, "application/json");
            }

            Response.StatusCode = (int)System.Net.HttpStatusCode.BadGateway;
            var safeMessage = string.IsNullOrWhiteSpace(stopResult.ErrorMessage)
                ? "Upstream stop unavailable."
                : stopResult.ErrorMessage;
            return Content($"{{\"status\":\"Error\",\"message\":\"{safeMessage}\"}}", "application/json");
        }

        [HttpPost]
        [AllowAnonymous]
        public async Task<IActionResult> ConfirmStart([FromBody] ConfirmStartPayload request)
        {
            if (request == null || request.ReservationId == Guid.Empty)
            {
                Response.StatusCode = (int)System.Net.HttpStatusCode.BadRequest;
                return Content("{\"status\":\"Error\",\"message\":\"reservationId required\"}", "application/json");
            }

            var startResult = await PostAsync("Payments/ConfirmStart", new
            {
                reservationId = request.ReservationId
            });

            if (startResult.Success)
            {
                if (!IsJsonObjectPayload(startResult.Payload))
                {
                    Response.StatusCode = (int)System.Net.HttpStatusCode.BadGateway;
                    return Content("{\"status\":\"Error\",\"message\":\"Unexpected upstream start response.\"}", "application/json");
                }

                return Content(startResult.Payload ?? "{}", "application/json");
            }

            if (IsJsonObjectPayload(startResult.Payload))
            {
                Response.StatusCode = ExtractStatus(startResult.Payload) == "NotFound"
                    ? (int)System.Net.HttpStatusCode.NotFound
                    : (int)System.Net.HttpStatusCode.BadGateway;
                return Content(startResult.Payload, "application/json");
            }

            Response.StatusCode = (int)System.Net.HttpStatusCode.BadGateway;
            var safeMessage = string.IsNullOrWhiteSpace(startResult.ErrorMessage)
                ? "Upstream start unavailable."
                : startResult.ErrorMessage;
            return Content($"{{\"status\":\"Error\",\"message\":\"{safeMessage}\"}}", "application/json");
        }

        [HttpPost]
        [AllowAnonymous]
        public async Task<IActionResult> RequestR1Invoice([FromBody] R1InvoicePayload request)
        {
            if (request == null || request.ReservationId == Guid.Empty)
            {
                Response.StatusCode = (int)System.Net.HttpStatusCode.BadRequest;
                return Json(new { success = false, status = "Invalid", message = "Reservation id is required." });
            }

            if (!request.BuyerDataConfirmed)
            {
                Response.StatusCode = (int)System.Net.HttpStatusCode.BadRequest;
                return Json(new { success = false, status = "ConfirmationRequired", message = "Confirm that invoice data is correct before saving." });
            }

            var apiResult = await PostAsync("Payments/RequestR1", new
            {
                reservationId = request.ReservationId,
                buyerCompanyName = (request.BuyerCompanyName ?? string.Empty).Trim(),
                buyerOib = NormalizeOib(request.BuyerOib),
                buyerCountry = (request.BuyerCountry ?? string.Empty).Trim().ToUpperInvariant(),
                buyerStreet = (request.BuyerStreet ?? string.Empty).Trim(),
                buyerPostalCode = (request.BuyerPostalCode ?? string.Empty).Trim(),
                buyerCity = (request.BuyerCity ?? string.Empty).Trim(),
                buyerEmail = (request.BuyerEmail ?? string.Empty).Trim(),
                buyerTaxIdentifier = (request.BuyerTaxIdentifier ?? string.Empty).Trim(),
                buyerRegistrationNumber = (request.BuyerRegistrationNumber ?? string.Empty).Trim(),
                buyerIdentifierIsVatRegistration = request.BuyerIdentifierIsVatRegistration,
                buyerDataConfirmed = request.BuyerDataConfirmed,
                buyerDataVersion = request.BuyerDataVersion
            });

            var status = ExtractStatus(apiResult.Payload) ?? "Error";
            if (!apiResult.Success)
            {
                Response.StatusCode = (int)System.Net.HttpStatusCode.BadRequest;
                return Json(new
                {
                    success = false,
                    status,
                    message = ExtractMessage(apiResult.Payload) ?? apiResult.ErrorMessage ?? "Unable to save R1 invoice request."
                });
            }

            return Json(new
            {
                success = true,
                status,
                message = string.Equals(status, "UpdatedMetadataPending", StringComparison.OrdinalIgnoreCase)
                    ? "R1 invoice details were saved. Payment metadata synchronization is pending."
                    : "R1 invoice details were saved successfully.",
                buyerCountry = (request.BuyerCountry ?? string.Empty).Trim().ToUpperInvariant(),
                buyerTaxIdentifier = (request.BuyerTaxIdentifier ?? request.BuyerOib ?? string.Empty).Trim(),
                buyerCompanyName = (request.BuyerCompanyName ?? string.Empty).Trim()
            });
        }

        private string GetReturnUrl(string origin)
        {
            if (!string.IsNullOrWhiteSpace(origin) &&
                string.Equals(origin, "public", StringComparison.OrdinalIgnoreCase))
            {
                return Url.Action("Map", "Public");
            }

            return Url.Action("Index", "Home");
        }

        private string GetViewName(string origin)
        {
            if (!string.IsNullOrWhiteSpace(origin) &&
                string.Equals(origin, "public", StringComparison.OrdinalIgnoreCase))
            {
                return "PublicResult";
            }

            return "Result";
        }

        /// <summary>
        /// Clears the public recovery cookie unless the reservation is still active (<c>Authorized</c>,
        /// <c>StartRequested</c>, <c>Charging</c> or <c>WaitingForDisconnect</c>). The cookie expires on its own
        /// (<see cref="PublicPaymentRecoveryCookie"/> lifetime) and is cleared by the start page once the reservation
        /// ends.
        /// </summary>
        private void ClearRecoveryCookieUnlessActive(string status)
        {
            if (!IsActiveSessionStatus(status))
            {
                ClearRecoveryCookie();
            }
        }

        private void ClearRecoveryCookie()
        {
            Response.Cookies.Delete(
                PublicPaymentRecoveryCookie.CookieName,
                new CookieOptions
                {
                    Path = "/",
                    Secure = Request.IsHttps,
                    SameSite = SameSiteMode.Lax
                });
        }

        private async Task<(bool Success, string Payload, string ErrorMessage)> PostAsync(string relativePath, object payload)
        {
            string serverApiUrl = Config.GetValue<string>("ServerApiUrl");
            string apiKeyConfig = Config.GetValue<string>("ApiKey");

            if (string.IsNullOrWhiteSpace(serverApiUrl))
            {
                return (false, null, L("ServerNotConfigured", "Server API URL is not configured."));
            }

            if (!serverApiUrl.EndsWith('/'))
            {
                serverApiUrl += "/";
            }

            var targetUri = new Uri(new Uri(serverApiUrl), relativePath);

            try
            {
                using var httpClient = new HttpClient();
                int timeoutSeconds = Config.GetValue<int?>("ServerApiTimeoutSeconds") ?? 65;
                httpClient.Timeout = TimeSpan.FromSeconds(Math.Max(30, timeoutSeconds));

                if (!string.IsNullOrWhiteSpace(apiKeyConfig))
                {
                    httpClient.DefaultRequestHeaders.Add("X-API-Key", apiKeyConfig);
                }

                string jsonPayload = JsonConvert.SerializeObject(payload);
                using var content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");

                HttpResponseMessage response = await httpClient.PostAsync(targetUri, content);
                string responsePayload = await response.Content.ReadAsStringAsync();

                if (response.IsSuccessStatusCode)
                {
                    return (true, responsePayload, null);
                }
                else
                {
                    Logger.LogWarning("PaymentsController => POST {Path} failed: {StatusCode} / {Payload}", relativePath, response.StatusCode, responsePayload);
                    return (false, responsePayload, response.StatusCode.ToString());
                }
            }
            catch (Exception exp)
            {
                Logger.LogError(exp, "PaymentsController => POST {Path} failed: {Message}", relativePath, exp.Message);
                return (false, null, exp.Message);
            }
        }

        private async Task<(bool Success, string Payload, string ErrorMessage)> GetAsync(string relativePath)
        {
            string serverApiUrl = Config.GetValue<string>("ServerApiUrl");
            string apiKeyConfig = Config.GetValue<string>("ApiKey");

            if (string.IsNullOrWhiteSpace(serverApiUrl))
            {
                return (false, null, L("ServerNotConfigured", "Server API URL is not configured."));
            }

            if (!serverApiUrl.EndsWith('/'))
            {
                serverApiUrl += "/";
            }

            var targetUri = new Uri(new Uri(serverApiUrl), relativePath);

            try
            {
                using var httpClient = new HttpClient();
                int timeoutSeconds = Config.GetValue<int?>("ServerApiTimeoutSeconds") ?? 65;
                httpClient.Timeout = TimeSpan.FromSeconds(Math.Max(30, timeoutSeconds));

                if (!string.IsNullOrWhiteSpace(apiKeyConfig))
                {
                    httpClient.DefaultRequestHeaders.Add("X-API-Key", apiKeyConfig);
                }

                HttpResponseMessage response = await httpClient.GetAsync(targetUri);
                string responsePayload = await response.Content.ReadAsStringAsync();

                if (response.IsSuccessStatusCode)
                {
                    return (true, responsePayload, null);
                }

                Logger.LogWarning("PaymentsController => GET {Path} failed: {StatusCode} / {Payload}", relativePath, response.StatusCode, responsePayload);
                return (false, responsePayload, response.StatusCode.ToString());
            }
            catch (Exception exp)
            {
                Logger.LogError(exp, "PaymentsController => GET {Path} failed: {Message}", relativePath, exp.Message);
                return (false, null, exp.Message);
            }
        }

        private static bool IsJsonObjectPayload(string payload)
        {
            if (string.IsNullOrWhiteSpace(payload))
            {
                return false;
            }

            try
            {
                return JToken.Parse(payload) is JObject;
            }
            catch
            {
                return false;
            }
        }

        private static string ExtractStatus(string payload)
        {
            if (string.IsNullOrWhiteSpace(payload)) return null;
            try
            {
                var json = JsonConvert.DeserializeObject<Dictionary<string, object>>(payload);
                if (json != null && json.TryGetValue("status", out var statusValue))
                {
                    return statusValue?.ToString();
                }
            }
            catch
            {
                // ignore parse errors
            }
            return null;
        }

        private string MapStatusToMessage(string status, string payload, string fallbackMessage = null)
        {
            switch (status)
            {
                case "Accepted":
                case ChargePaymentReservationState.Authorized:
                case ChargePaymentReservationState.StartRequested:
                    return L("PaymentAuthorizedMessage", "Payment authorized. Charging session will start shortly.");
                case "Rejected":
                    return L("StartTransactionRejected", "Start request rejected by the charger.");
                case "Timeout":
                    return L("Timeout", "No response received from the charger in time.");
                case "ChargerOffline":
                    return L("ChargerOffline", "The charger is currently offline.");
                case "Cancelled":
                    return L("PaymentCancelled", "Payment cancelled.");
                default:
                    string errorMessage = ExtractMessage(payload);
                    if (!string.IsNullOrWhiteSpace(errorMessage))
                    {
                        return errorMessage;
                    }
                    return fallbackMessage ?? L("StartTransactionError", "An error occurred while starting the transaction.");
            }
        }

        private static bool ExtractBool(string payload, string propertyName)
        {
            if (string.IsNullOrWhiteSpace(payload)) return false;
            try
            {
                var token = JObject.Parse(payload)[propertyName];
                return token != null && token.Type == JTokenType.Boolean && token.Value<bool>();
            }
            catch
            {
                // ignore parse errors
            }
            return false;
        }

        private string ExtractMessage(string payload)
        {
            if (string.IsNullOrWhiteSpace(payload))
            {
                return null;
            }

            try
            {
                var json = JObject.Parse(payload);
                var message = json["message"]?.Value<string>();
                if (!string.IsNullOrWhiteSpace(message))
                {
                    return message;
                }

                var error = json["error"]?.Value<string>();
                if (!string.IsNullOrWhiteSpace(error))
                {
                    return error;
                }
            }
            catch
            {
                // ignore parse errors
            }

            return null;
        }

        private static string NormalizeOib(string oib)
        {
            if (string.IsNullOrWhiteSpace(oib))
            {
                return null;
            }

            var digits = new string(oib.Where(char.IsDigit).ToArray());
            return digits.Length == 0 ? null : digits;
        }

        /// <summary>
        /// Croatian OIB validation (ISO 7064 MOD 11,10).
        /// </summary>
        private static bool IsValidOib(string oibDigits)
        {
            if (string.IsNullOrWhiteSpace(oibDigits) || oibDigits.Length != 11 || oibDigits.Any(c => c < '0' || c > '9'))
            {
                return false;
            }

            int a = 10;
            for (int i = 0; i < 10; i++)
            {
                a = a + (oibDigits[i] - '0');
                a = a % 10;
                if (a == 0) a = 10;
                a = (a * 2) % 11;
            }

            int control = 11 - a;
            if (control == 10) control = 0;
            return control == (oibDigits[10] - '0');
        }

        private string L(string key, string fallback)
        {
            var value = _localizer[key];
            return value.ResourceNotFound ? fallback : value.Value;
        }

        private class ConfirmPayload
        {
            public Guid ReservationId { get; set; }

            /// <summary>
            /// Provider checkout reference from the return URL (Stripe session id). Null when the provider
            /// appends nothing to the return URL; it is then sent as an explicit JSON null, which the server's
            /// Newtonsoft.Json deserializer binds to a null string.
            /// </summary>
            [JsonProperty(NullValueHandling = NullValueHandling.Include)]
            public string CheckoutSessionId { get; set; }
        }

        private class CancelPayload
        {
            public Guid ReservationId { get; set; }
            public string Reason { get; set; }
        }

        public class ConfirmStartPayload
        {
            public Guid ReservationId { get; set; }
        }

        public class StopPayload
        {
            public Guid ReservationId { get; set; }
        }

        public class R1InvoicePayload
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
    }
}
