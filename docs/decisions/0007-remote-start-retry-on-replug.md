# 0007 - Remote start retry on re-plug

Status: accepted

## Context

Some charge points accept a `RemoteStartTransaction` and then ignore it. An example is an Alfen charger whose cable was plugged in for several minutes before the paid start arrived: it reports vendor error code `304` ("Cable connected without tag remove cable retry") in a `Preparing` status notification and starts only after the cable is plugged out and in again. The server stopped at `StartRequested`, the customer re-plugged, nothing was re-sent, and the reservation ended in `StartTimeout` with its hold released. Some other chargers flap between `Available` and `Preparing` on their own, so any automatic re-send must be bounded.

## Decision

1. **A sub-state on `StartRequested`, not a new status.** `ChargePaymentReservation` gets `AwaitingReplugAtUtc`, `LastConnectorFault` and `RemoteStartRetryCount` (migration `AddRemoteStartRetryState`). The status set, the connector lock rules and every consumer of the status stay unchanged.
2. **Mark first, send second.** A status notification that shows the start was ignored marks the reservation (always on, no charger command) and extends its deadline by a capped grace. Re-sending is a separate step behind `Payments:RemoteStartRetry:Enabled` (default off), triggered by a clean `Preparing` and bounded by `MaxRetries`, `MinIntervalSeconds` and a deadline extension cap.
3. **Detection is configuration, not code.** `ReplugFaultRules` match the vendor from the boot notification plus the vendor error code or the info text (the code was not always logged). Defaults cover the Alfen case. Fault details live in memory on the live connector.
4. **A retry never ends the reservation.** It has its own send path. A rejected, errored or unanswered retry keeps `StartRequested` and the payment hold, records `Retry:<result>` and marks the reservation again; only the start deadline (or a StartTransaction) decides the outcome. The first start keeps its existing rule (a non-accepted answer rejects the reservation).
5. **Claims are conditional updates.** The retry is claimed with `TryCommitReservationTransition` on the observed retry count, and its result is stored with a second update that requires an unlinked reservation, so parallel notifications, several server instances and a late StartTransaction cannot double-send or overwrite each other. The start-timeout sweep closes a start only if the deadline it read is still current.
6. **Defer instead of send into a known fault.** With the flag on, a first start is not sent while the connector shows a re-plug fault; the reservation waits as `AwaitingPlug` and the next clean `Preparing` starts it through the existing claim.
7. **Customer-facing hint.** `Payments/Status` returns `startHint`; the re-plug and stalled hints appear only when retrying is enabled.
8. **Automatic only for a quick re-plug; otherwise the payer confirms.** A charge point does not report whose vehicle is connected, so after a longer gap a re-plug may be another driver charging on the first payer's card. The unplug time is stored (`ReplugUnpluggedAtUtc`, migration `AddReplugUnpluggedAt`) and a start is sent on its own only within `ReplugAutoStartSeconds` (default 60). After that, or when the unplug was not seen, the status page asks the payer and only `Payments/ConfirmStart` sends it. The first unplug counts, so repeated plugging cannot reopen the window.

## Alternatives Considered

- **A new `AwaitingReplug` status.** Clearer in the database, but it touches the connector lock lists (SQL computed column and SQLite key), the sweeps, settlement and every status consumer for what is a UX and retry detail. Rejected.
- **Reuse the first-start path for retries.** It would also cancel the payment hold when a retry is rejected, ending a reservation whose first start was accepted. Rejected.
- **Send the retry on every `Available` to `Preparing` change.** Flapping chargers would be hammered, and a customer could be charged for a session the page said had failed. The marking requirement, the retry cap and the minimum interval bound it.
- **Start automatically until the deadline.** Simpler, but anyone who plugs in during those minutes would charge at the payer's expense. Rejected.
- **Always ask for a confirmation.** Safest, but it adds a step to the common case of a driver who re-plugs at once as asked. Available with `ReplugAutoStartSeconds = 0`.
- **Fix it on the charger.** Not possible for deployed units.

## Consequences

- The flag is off by default; enabling it is a per-deployment decision after checking the charge point models in use.
- A late StartTransaction from an earlier start still links the reservation; a second accepted start on a charger that already runs a transaction is the residual double-start risk, documented in the operations guide.
- Another driver who plugs in within the automatic window still starts on the first payer's card; the window limits this risk but does not remove it.
- New configuration and database columns are documented in [Operations](../operations.md#remote-start-retry-settings); the behavior is in [Features](../features.md).
