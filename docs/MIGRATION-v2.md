# Cirreum.Communications.Email.SendGrid v1 → v2 Migration

## Why v2

v2 is the package's move to .NET 11, on `Cirreum.Communications.Email` 2.0. It also brings the service in line with
the `IEmailService` contract: cancellation is thrown, and an invalid address fails on its own.

## Breaking Changes — Find/Replace Table

| Removed or changed | Replace with |
|---|---|
| `net10.0` | `net11.0`. A `net10.0` application stays on 1.x. |
| `IdempotencyKey` sent as an `Idempotency-Key` email header | Not sent. Deduplicate in the application. |
| A cancelled send returned as a failed result | `OperationCanceledException` |
| A `TemplateKey` missing from `TemplateMap`, sent without a template | A validation failure naming the key |

## New Capabilities

None.

## Migration Walkthrough

1. **Target `net11.0`** and use the .NET 11 SDK.
2. **If you set `IdempotencyKey` to avoid duplicates,** record each send in the application instead. SendGrid
   does not deduplicate; the header only reached the recipient.
3. **Handle `OperationCanceledException`** where a send can be cancelled.
4. **Check `TemplateKey` values** against `TemplateMap`. A key that is not there now fails instead of sending
   the message without a template.
5. **If you read shared-message bulk results,** an invalid address now has a failed result of its own, and the
   message is still sent to the others. In 1.x the address went into the request with the rest.

## What Didn't Change

- The configuration section, the instance settings and the registration methods.
- `IEmailService` signatures, `EmailResult` and `EmailResponse`.

## Downstream Package Impact

None. No Cirreum package references this one.
