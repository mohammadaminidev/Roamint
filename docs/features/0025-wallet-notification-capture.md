# 0025 — Google Wallet capture: payment notification → relay → bot message → expense

> **Depends on 0024.** This is a second source for the relay inbox and a second kind of
> `InboxItem`. The relay side (step 1 below) can ship on its own today; the Roamint side
> slots in after 0024 steps 2–5.

## Context

Most card spending goes through Google Wallet tap-to-pay, and today each of those payments
still has to be typed into the household Telegram group by hand (0024). Google Wallet shows
a notification for every payment, and that notification already carries the amount and the
merchant. The goal: **the payment appears in the Telegram group by itself**, and becomes an
expense with no typing when the merchant is known, or with a one-word reply when it isn't.

Scope is **one payer**: only the user's phone forwards Wallet notifications. The partner
keeps writing expenses in the chat as in 0024; nothing changes for them.

There is no Google API for Wallet transaction history, and Takeout is manual and incomplete
for card payments. The phone's notification is the only near-real-time signal.

### What this is *not*

- **Not** bank SMS parsing. Same pipe, different parser; not built until wanted.
- **Not** a phone app. A stock automation app (MacroDroid) forwards the notification;
  Roamint ships no Android code.
- **Not** a userbot posting as the user. The bot posts the payment message (see below).

## Decisions

### Why the relay posts the message

**A bot never receives messages sent by bots, including its own.** If the phone posted the
payment to the group through the Bot API, the relay's webhook would never see it. So the
phone talks to the relay, and the relay both **stores** the payment and **posts** it to the
group. This is the second thing the Worker does beyond storing (0024 already lets it react
👀), and it is what makes the payment visible in the chat while Roamint is off.

### Phone → relay (`tools/inbox-relay/`)

- **MacroDroid macro**: trigger = notification posted by Google Wallet; action = HTTP
  `POST /wallet` with JSON `{ title, text, postedAt }` built from the notification's title,
  body and the phone's clock, and `Authorization: Bearer <WALLET_API_KEY>`. Setup goes in
  `tools/inbox-relay/README.md`. Needs Android notification access granted to MacroDroid.
- **Own key, not the inbox key.** `WALLET_API_KEY` is a separate Worker secret. The phone can
  only *add* payments; it can't read or ack the inbox.
- **Dedup key**: `external_id = sha256(postedAt + title + text)` (hex). A macro retry is a
  no-op through the existing `UNIQUE(source, external_id)`. `source = 'gwallet'`.
- **Post on first store only**: insert → if new, `sendMessage` to the group (the single chat
  in `WALLET_CHAT_ID`) with the **raw** notification:
  `💳 <title>\n<text>`. Then
  `UPDATE inbox SET payload = json_set(payload, '$.botMessageId', ?)` so Roamint knows which
  chat message belongs to this payment. **No schema change.**
- **The Worker does not parse.** Same rule as 0024: no domain in the relay. Posting the raw
  text also means the real notification format becomes visible in the chat from the first
  payment, which this design doesn't have samples of yet.
- **Best-effort send.** A failed `sendMessage` still returns 200 (the payment is stored);
  `botMessageId` stays absent and Roamint posts the message itself when it processes the item.

### Roamint side

- **Same `InboxItem`, new source.** A `gwallet` envelope becomes an `InboxItem` exactly like
  a Telegram one; the drain (`InboxPuller`) is unchanged. The item also keeps an
  **`AnchorExternalId`** (`"<chat>:<botMessageId>"`): the chat message that represents it.
- **Parsing reuses the 0024 LLM extractor**, with the source passed in so the prompt reads
  the text as a card notification: `{ amount, currency, merchant }`. No samples exist yet,
  so a regex would be written blind; the LLM tolerates whatever the format turns out to be,
  and 0024's validation (amount > 0, supported currency) still applies. **The date is the
  notification's `postedAt`, never extracted.** If the LLM proves flaky on this fixed
  format, replace it with a regex built from the stored payloads — the raw text is kept.
- **Payer is configuration**: `Household:WalletPayer` = the user's member `Key`. Every
  `gwallet` item is `PaidBy` that member.
- **Merchant → category through the existing item mappings (0016/0021).** The merchant name
  is used as the `SourceText` for `MatchItemAsync`, exact and normalised. A hit gives a
  description, unit and category, so the payment auto-records — subject to 0024's other
  conditions (explicit currency, no 0022 twin). Nothing new to learn or store: a merchant is
  just another external text with a learned mapping.
- **Reply-to-annotate.** A reply in the group to a 💳 message arrives as a normal Telegram
  update with `reply_to_message.message_id`. Before the 0024 extraction runs, Roamint checks
  whether that id is the anchor of a `gwallet` item. If so, the reply is **not a new
  expense**; it annotates the payment:
  - The reply text goes through `MatchItemAsync`. **Hit** → record the payment with that item
    and category, and learn `merchant → item` via `RecordItemMapping`, so the next payment at
    that merchant needs no reply. **Miss** → the payment stays in review with the reply text
    as its description; confirming it in the app learns both mappings.
  - The reply's own `InboxItem` is `Ignored` (it carries no payment of its own).
  - Replies to a payment already `Linked` are ignored in V1 (see Open questions).
- **Status by editing the 💳 message, not reacting to it.** The bot owns the message, so
  `editMessageText` is reliable; the raw text stays and a status line is appended:
  `→ 12,500 AMD · Groceries 👍`, `→ 12,500 AMD · ✍ reply with what this was`, or
  `→ couldn't read this 🤷`. 0024's `IInboxApi.ReactAsync(id, InboxReaction)` keeps its
  state-based contract; the Telegram adapter reacts for `telegram` items and edits the
  anchor for `gwallet` items. The status line needs the parsed amount and category, so the
  call becomes `ReactAsync(id, InboxReaction, string? detail)`.
- **No separate detail reply.** 0024 replies once with the understood amount because the
  amount came from free text. Here the edited status line already shows it.
- **Duplicates with manual entries.** If someone also writes the same payment in the chat,
  the 0022 guard catches the twin and sends it to review, as in 0024.

## Domain model

### Receipts — `InboxItem` (modified)

- `Source` gains `"gwallet"`.
- `AnchorExternalId : string?` — the chat message that stands for this item; set at accept
  time from the payload's `botMessageId`, or later via `SetAnchor` when Roamint had to post
  the message itself. Indexed for the reply lookup.
- `Annotate(string text)` — only on a `gwallet` item in `Parsed` (not `Linked`); stores
  `Note` (trimmed, non-empty). It replaces the description on the draft line.

`SentOnUtc` for a `gwallet` item is the notification's `postedAt`. Existing invariants and
the state machine are unchanged.

### Expenses

No change beyond 0024's `PaidBy`.

## Public surface

- **Relay HTTP**: `POST /wallet` (bearer `WALLET_API_KEY`) with body
  `{ title: string, text: string, postedAt: string }` → 200 (stored or duplicate), 400
  (malformed), 401. New Worker secrets/vars: `WALLET_API_KEY`, `WALLET_CHAT_ID`.
- **`IInboxApi`** (Receipts.Contracts):
  - `AnnotateAsync(Guid replyItemId, ct)` → `AnnotateResult(Guid? PaymentItemId)`. Returns
    the annotated payment item, or null when the reply's anchor matches no open payment.
  - `ReactAsync` gains `string? detail`.
- **Host**: `Household:WalletPayer` option; `InboxProcessingWorker` checks for a reply
  annotation before extraction.

## Delivery steps (one reviewable change each)

1. **Relay**: `POST /wallet` + post `💳` message + `botMessageId` write-back + tests, README
   with the MacroDroid macro. Useful on its own: payments show up in the chat right away,
   and the real notification format becomes visible.
2. *(0024 steps 2–5 land.)*
3. **Receipts**: `InboxItem.AnchorExternalId` + `Annotate` + migration; `gwallet` accepted.
4. **Receipts Infrastructure**: extractor prompt for the notification source;
   `editMessageText` in the Telegram adapter.
5. **Host**: merchant matching, reply-to-annotate, payer from config.

## Open questions

- **Correcting a recorded payment from the chat.** A reply to a 👍 payment that names a
  different item could `Correct` the expense and overwrite the merchant mapping. Deferred
  until a wrong auto-category actually happens.
- **Refunds and declined payments.** Unknown whether Wallet shows a notification for them or
  what it looks like. The LLM returns `isExpense = false` for anything that isn't a payment;
  revisit once a real one has been seen.
- **Currency.** A USD card paying in AMD may show either currency. The notification shows
  what it shows; record that, since Wallet balances per card are V3+.
- **Merchant names that cover many kinds of spending** (a hypermarket selling both groceries
  and household items). One mapping per merchant puts all of it in one category. Fine for V1;
  a reply can still override while the payment is in review.

## Verification

- **Relay**: `POST /wallet` without/with wrong key → 401, nothing stored; same body twice →
  one row and one 💳 message; stored row's payload carries `botMessageId`; a failed
  `sendMessage` (fake fetch) still stores the row and returns 200; `/inbox` with the wallet
  key → 401.
- **Domain**: `Annotate` only on `gwallet` + `Parsed`; rejects empty text.
- **Host** (fake relay + fake extractor): known merchant → recorded with `PaidBy` = wallet
  payer, dated to `postedAt`, anchor edited with 👍; unknown merchant → review, anchor edited
  with ✍; a reply with a known item → recorded, mapping learned, the next payment at that
  merchant auto-records; a reply to a non-anchor message goes through normal 0024 parsing.
- **End-to-end (manual)**: stop Roamint → pay with the phone → 💳 message appears in the
  group within seconds → reply with an item name → start Roamint → expense recorded with the
  reply's category and the 💳 message shows 👍 → pay at the same merchant again → recorded
  with no reply.
