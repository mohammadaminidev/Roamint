# 0027 — Inbox failure reasons

## Context

A Telegram message the extractor couldn't read shows as "Couldn't read" (0026), but nothing records why. On
30 Nov every item was failing because the Gemini free tier allows 20 requests a day and that quota was used up
(HTTP 429). The page couldn't say so, and the extractor's exception was swallowed without being logged. As a
result, Retry looked broken when it was really rate-limited. (The page's stuck "Retrying…" was a separate host
bug, fixed alongside: the worker now signals every finished attempt, not only a change of status.)

## Decisions

- **Classify the failure at the boundary that knows the cause.** The extractor (Infrastructure) is the only
  layer that sees `ClientResultException` status codes, HTTP failures and timeouts. It logs the full exception
  and rethrows an `InboxExtractionException` that carries a short, human reason. The Application handler stays
  provider-agnostic. It stores `ex.Reason` for that type and a generic reason for anything else.
- **Reason buckets.** These cover what actually happens, nothing more:
  429 → quota/rate limit; 401/403 → key rejected; other HTTP status → "AI service error (NNN)"; network failure
  or timeout → can't reach the AI service; a reply that isn't JSON → reply wasn't readable; no key configured →
  says so. The raw provider message isn't stored, because Gemini's 429 body is a multi-kilobyte blob.
- **Persisted on the aggregate as `FailureReason`** (nullable, ≤ 200 chars). `MarkFailed(reason)` sets it, and
  any later read (`Parse` / `Ignore`) clears it. It's a column, not an event: the page needs the current reason,
  not its history.
- **Timeouts no longer escape.** An `HttpClient` timeout surfaces as a `TaskCanceledException` while the
  caller's token isn't cancelled. The handler's `when (ex is not OperationCanceledException)` used to let it
  through to the worker, which left the item `Received` without a reason. The extractor now converts it.
- Logging uses the `LoggerMessage` source generator (CA1848). This is the first logger in the Receipts module.

## Domain model

`InboxItem`:
- `+ string? FailureReason` (`MaxFailureReasonLength = 200`; longer input is truncated, blank becomes a generic
  reason).
- `MarkFailed(string reason)` replaces `MarkFailed()`. The rest of the invariants are unchanged (only from
  `Received` / `Failed`).
- `Parse` and `Ignore` clear `FailureReason`.

Application: `InboxExtractionException(string reason)`, the contract `IInboxExtractor` throws when it can name
the cause.

## Public surface

`InboxItemDto` gains `string? FailureReason`. The inbox page shows it under a "Couldn't read" item.

## Open questions

- Auto-backoff on 429 (stop the startup sweep from burning quota). Deferred: the reason on screen is enough to
  stop pointless Retry taps.

## Verification

- Domain tests: `MarkFailed` stores and truncates the reason, and `Parse` after a failure clears it.
- Handler test: an `InboxExtractionException` reason is stored, and any other exception gets the generic reason.
- Extractor tests: a 429 `ClientResultException` maps to the quota reason, and a non-JSON reply maps to the
  unreadable reason.
- Manually: with the quota used up, Retry on `/inbox` goes back to "Couldn't read" with the quota reason shown.
