# Cirreum.Communications.Email.SendGrid 2.0.0-preview.1 — SendGrid email on .NET 11

The first preview of Cirreum.Communications.Email.SendGrid 2.0.0, the package's move to .NET 11.

## What's in this preview

**Targets `net11.0`,** on `Cirreum.Communications.Email` and `Cirreum.ServiceProvider` 2.0.0-preview.1.
`net10.0` applications stay on 1.x.

**An invalid address fails on its own.** The shared-message bulk send never checked its recipients: it reported
every address as valid with `validateOnly`, and otherwise put an invalid address in the same request as the valid
ones. Each address is now checked, and the message is still sent to the others.

**Cancellation reaches the caller.** A cancelled send returned a failed result saying "A task was canceled"; it now
throws `OperationCanceledException`, from the single and bulk sends and while waiting to retry.

**`IdempotencyKey` is no longer sent.** It became a header on the email itself, and SendGrid does not deduplicate.

**Smaller fixes.** A `TemplateKey` missing from `TemplateMap` fails validation, bulk results come back in the order
of their input, a null message throws `ArgumentNullException`, and a message without a recipient reports an empty
address instead of null.

## Compatibility

Breaking: see [MIGRATION-v2.md](MIGRATION-v2.md). This is a prerelease; the 2.0.0 surface may still change before GA.

## See also

- [MIGRATION-v2.md](MIGRATION-v2.md)
- [CHANGELOG.md](CHANGELOG.md) — `[Unreleased]` collects every 2.0.0 change across the previews.
