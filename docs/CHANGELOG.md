# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Breaking

- Targets `net11.0` only. `net10.0` applications stay on 1.x. See [MIGRATION-v2.md](MIGRATION-v2.md).
- On `Cirreum.Communications.Email` and `Cirreum.ServiceProvider` 2.0.
- `IdempotencyKey` is no longer sent. It became an `Idempotency-Key` header on the email itself, which reached
  the recipient; SendGrid does not deduplicate sends.
- A cancelled send throws `OperationCanceledException`. It was returned as a failed result.
- A `TemplateKey` that is not in the `TemplateMap` fails validation. The message was sent without a template.

### Changed

- The shared-message `SendBulkEmailAsync` checks each address. An invalid one is reported as a failed result,
  with `validateOnly` too, and the message is sent to the others.
- Both `SendBulkEmailAsync` overloads return their results in the order of their input.

### Fixed

- The shared-message `SendBulkEmailAsync` throws `ArgumentNullException` for a null message, not
  `NullReferenceException`.
- A message without a recipient returns a result whose `EmailAddress` is empty, not null.

## [1.0.30] - 2026-12-14

### Updated

- Updated NuGet packages (.NET 10.0.16 security servicing wave).

## [1.0.29] - 2026-12-02

### Fixed

- Every send failed with a `NullReferenceException` before anything reached SendGrid:
  `SendEmailAsync` and both `SendBulkEmailAsync` overloads added recipients to a
  personalization list the SendGrid SDK had not created. The list is now assigned.
- A message with headers, custom args, an idempotency key, a priority or template data was
  built with an extra personalization that carried those values and no recipient, which the
  mail-send API rejects. Headers and custom args are now set on the message, and template
  data on each recipient's personalization, so a shared-template bulk send delivers the
  template data to every recipient.
- Empty `Cc` and `Bcc` lists are no longer sent as empty arrays.

  The repo's first test project (`tests/Cirreum.Communications.Email.SendGrid.Tests.slnx`)
  covers the request each send path builds.

## [1.0.28] - 2026-12-02

### Updated

- Updated `Cirreum.Communications.Email` to 1.0.114, which renames `EmailResult.CirreumelationId`
  to `EmailResult.CorrelationId`. This provider does not set the property.

## [1.0.27] - 2026-11-29

### Updated

- Updated NuGet packages (.NET 10.0.15 servicing wave).

## [1.0.26] - 2026-10-25

### Updated

- Updated NuGet packages.

## [1.0.25] - 2026-08-24

### Updated

- Updated NuGet packages.

## [1.0.24] - 2026-08-17

### Updated

- Updated NuGet packages.

## [1.0.23] - 2026-08-04

### Updated

- Updated NuGet packages (Cirreum spine 4.2.0 wave: `Cirreum.Contracts` 4.2.0 / `Cirreum.Domain` 4.2.0 and current patch releases).

## [1.0.22] - 2026-07-29

### Updated

- Updated NuGet packages.

## [1.0.21] - 2026-07-20

### Updated

- Updated NuGet packages.

## [1.0.20] - 2026-07-19

### Updated

- Updated NuGet packages.

## [1.0.19] - 2026-07-04

### Updated

- Updated NuGet packages.

## [1.0.18] - 2026-07-04

### Updated

- Updated NuGet packages.

## [1.0.17] - 2026-05-07

### Updated

- Updated NuGet packages.

## [1.0.16] - 2026-05-01

### Updated

- Updated NuGet packages.
