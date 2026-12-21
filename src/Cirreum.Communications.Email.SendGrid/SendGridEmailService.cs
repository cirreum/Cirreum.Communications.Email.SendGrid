namespace Cirreum.Communications.Email;

using Cirreum.Communications.Email.Configuration;
using Cirreum.Communications.Email.Logging;
using Microsoft.Extensions.Logging;
using SendGrid.Helpers.Mail;
using System.IO;

internal sealed class SendGridEmailService(
	SendGridClient sendGridClient,
	SendGridEmailInstanceSettings settings,
	ILogger<SendGridEmailService> logger
) : IEmailService {

	private const string LogHeader = "SendGrid Email";
	private const int MaxRetryBackoffExponent = 6;
	private const int JitterMinMs = 250;
	private const int JitterMaxMs = 1000;

	// --------------------------- Single Send ---------------------------
	public async Task<EmailResult> SendEmailAsync(
		EmailMessage message,
		CancellationToken cancellationToken = default) {
		ArgumentNullException.ThrowIfNull(message);

		// If From is empty, use instance DefaultFrom
		var msg = this.EnsureFrom(message);

		var errors = this.Validate(msg);
		if (errors.Count > 0) {
			if (logger.IsEnabled(LogLevel.Warning)) {
				logger.LogWarning("{Header}: validation failed for primary To {To}: {Errors}", LogHeader, PrimaryAddress(msg), string.Join("; ", errors));
			}
			return new EmailResult {
				EmailAddress = PrimaryAddress(msg),
				Success = false,
				ErrorMessage = "Validation failed",
				ValidationErrors = errors
			};
		}

		cancellationToken.ThrowIfCancellationRequested();

		var to = msg.To.First();
		var toStr = to.ToString();
		var from = msg.From.ToString();
		try {
			logger.LogSendingEmail(
				LogHeader,
				toStr,
				from,
				msg.Subject ?? "<none>");
			var sg = await this.BuildSendGridMessageAsync(msg, cancellationToken: cancellationToken);
			var result = await this.SendWithRetryAsync(() =>
				sendGridClient.SendEmailAsync(sg, cancellationToken),
					to.Address,
					cancellationToken);
			return await this.MapResponseAsync(result, to.Address, cancellationToken);
		} catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
			// A cancellation by the caller is thrown to the caller, not returned as a failed result.
			if (logger.IsEnabled(LogLevel.Error)) {
				logger.LogError(ex, "{Header}: Error sending to {To}", LogHeader, to.Address);
			}
			return new EmailResult {
				EmailAddress = to.Address,
				Success = false,
				ErrorMessage = ex.Message,
				Provider = "SendGrid"
			};
		}

	}

	// -------------- Bulk – shared template/message --------------
	public async Task<EmailResponse> SendBulkEmailAsync(
		EmailMessage template,
		IEnumerable<EmailAddress> recipients,
		bool validateOnly = false,
		CancellationToken cancellationToken = default) {

		ArgumentNullException.ThrowIfNull(template);

		var list = recipients?.ToList() ?? [];
		if (list.Count == 0) {
			throw new ArgumentException("Recipient list cannot be empty", nameof(recipients));
		}

		// Ensure From default
		var frame = this.EnsureFrom(template);

		var frameErrors = this.Validate(frame, validateTo: false);
		if (frameErrors.Count > 0) {
			if (logger.IsEnabled(LogLevel.Warning)) {
				logger.LogWarning("{Header}: bulk frame validation failed: {Errors}", LogHeader, string.Join("; ", frameErrors));
			}
			var failed = list.Select(r => new EmailResult {
				EmailAddress = r.Address,
				Success = false,
				ErrorMessage = "Validation failed",
				ValidationErrors = frameErrors
			}).ToList();
			return new EmailResponse(0, failed.Count, failed);
		}

		// One slot per recipient, so the results come back in the order of the recipients. An invalid address
		// fails on its own and is not sent; the others still are.
		var results = new EmailResult[list.Count];
		var valid = new List<int>(list.Count);
		for (var i = 0; i < list.Count; i++) {
			var address = list[i].Address;
			if (string.IsNullOrWhiteSpace(address) || !EmailAddress.IsValidEmailAddress(address)) {
				results[i] = new EmailResult {
					EmailAddress = address ?? "",
					Success = false,
					ErrorMessage = "Validation failed",
					ValidationErrors = [$"Invalid recipient address: '{address}'."]
				};
			} else if (validateOnly) {
				results[i] = new EmailResult { EmailAddress = address, Success = true, Provider = "SendGrid" };
			} else {
				valid.Add(i);
			}
		}

		foreach (var indexes in valid.Chunk(Math.Max(1, settings.BulkOptions.MaxBatchSize))) {
			cancellationToken.ThrowIfCancellationRequested();
			var chunk = indexes.Select(i => list[i]).ToArray();

			try {
				// Build a single message with multiple personalization for efficiency
				var baseMsg = this.EnsureFrom(frame);
				baseMsg = baseMsg with { To = [] }; // we'll add To via personalization
				var sg = await this.BuildSendGridMessageAsync(baseMsg, includeTo: false, cancellationToken: cancellationToken);

				sg.Personalizations = [.. chunk.Select(addr => this.CreatePersonalization(baseMsg, [addr], [], []))];

				var response = await this.SendWithRetryAsync(() =>
					sendGridClient.SendEmailAsync(sg, cancellationToken),
					target: $"{chunk.Length} recipients",
					cancellationToken);
				var (status, retryAfter) = GetStatusAndRetryAfter(response);
				var success = status is >= 200 and < 300;
				var msgId = GetMessageId(response);
				var error = success ? null : await response.Body.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

				foreach (var i in indexes) {
					results[i] = new EmailResult {
						EmailAddress = list[i].Address,
						Success = success,
						MessageId = msgId,
						ErrorMessage = error,
						Provider = "SendGrid",
						StatusCode = status,
						RetryAfter = retryAfter
					};
				}

			} catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
				if (logger.IsEnabled(LogLevel.Error)) {
					logger.LogError(ex, "{Header}: error sending bulk chunk of size {Count}", LogHeader, chunk.Length);
				}
				foreach (var i in indexes) {
					results[i] = new EmailResult {
						EmailAddress = list[i].Address,
						Success = false,
						ErrorMessage = ex.Message,
						Provider = "SendGrid"
					};
				}
			}
		}

		var sent = results.Count(r => r.Success);
		var failedCount = results.Length - sent;
		return new EmailResponse(sent, failedCount, results);
	}

	// -------------- Bulk – fully personalized messages --------------
	public async Task<EmailResponse> SendBulkEmailAsync(
		IEnumerable<EmailMessage> messages,
		bool validateOnly = false,
		CancellationToken cancellationToken = default) {

		var list = messages?.ToList() ?? [];
		if (list.Count == 0) {
			throw new ArgumentException("Messages cannot be empty", nameof(messages));
		}

		// One slot per message, so the results come back in the order of the messages.
		var results = new EmailResult[list.Count];
		int sent = 0, failed = 0;

		await Parallel.ForEachAsync(
			Enumerable.Range(0, list.Count),
			new ParallelOptions {
				MaxDegreeOfParallelism = settings.BulkOptions.MaxConcurrency,
				CancellationToken = cancellationToken
			},
			async (index, token) => {
				var msg = list[index];
				try {
					var withFrom = this.EnsureFrom(msg);
					var errors = this.Validate(withFrom);
					if (errors.Count > 0) {
						results[index] = new EmailResult {
							EmailAddress = PrimaryAddress(withFrom),
							Success = false,
							ErrorMessage = "Validation failed",
							ValidationErrors = errors
						};
						Interlocked.Increment(ref failed);
						return;
					}

					if (validateOnly) {
						results[index] = new EmailResult {
							EmailAddress = PrimaryAddress(withFrom),
							Success = true,
							Provider = "SendGrid"
						};
						Interlocked.Increment(ref sent);
						return;
					}

					var sg = await this.BuildSendGridMessageAsync(withFrom, cancellationToken: token);

					var response = await this.SendWithRetryAsync(() =>
						sendGridClient.SendEmailAsync(sg, token),
						withFrom.To.First().Address,
						token);

					var mapped = await this.MapResponseAsync(
						response,
						withFrom.To.First().Address,
						token);

					results[index] = mapped;
					if (mapped.Success) {
						Interlocked.Increment(ref sent);
					} else {
						Interlocked.Increment(ref failed);
					}

				} catch (Exception ex) when (!token.IsCancellationRequested) {
					var target = PrimaryAddress(msg);
					logger.LogParallelBulkError(ex, LogHeader, target);
					results[index] = new EmailResult { EmailAddress = target, Success = false, ErrorMessage = ex.Message, Provider = "SendGrid" };
					Interlocked.Increment(ref failed);
				}
			});

		return new EmailResponse(sent, failed, results);
	}

	// ============================== Helpers ==============================

	private EmailMessage EnsureFrom(EmailMessage message) {
		if (string.IsNullOrWhiteSpace(message.From.Address)) {
			return message with { From = settings.DefaultFrom };
		}
		return message;
	}

	// The address a result is reported under: the first To, or empty when there is none.
	private static string PrimaryAddress(EmailMessage message) =>
		message.To is { Count: > 0 } to ? to[0].Address ?? "" : "";

	private List<string> Validate(EmailMessage message, bool validateTo = true) {
		var errors = new List<string>();

		if (validateTo && (message.To is null || message.To.Count == 0)) {
			errors.Add("At least one To recipient is required.");
		}

		var hasContent = !string.IsNullOrWhiteSpace(message.TextContent) ||
						!string.IsNullOrWhiteSpace(message.HtmlContent);
		var hasTemplate = !string.IsNullOrWhiteSpace(message.TemplateId) ||
						 !string.IsNullOrWhiteSpace(message.TemplateKey);

		if (!hasContent && !hasTemplate) {
			errors.Add("Either Text/Html content or TemplateKey/TemplateId must be provided.");
		}

		if (string.IsNullOrWhiteSpace(message.TemplateId)
			&& !string.IsNullOrWhiteSpace(message.TemplateKey)
			&& !settings.TemplateMap.ContainsKey(message.TemplateKey)) {
			errors.Add($"TemplateKey '{message.TemplateKey}' is not in the TemplateMap.");
		}

		// Validate all recipients addresses
		var recipients = (message.To ?? [])
			.Concat(message.Cc ?? [])
			.Concat(message.Bcc ?? []);
		foreach (var recipient in recipients) {
			if (string.IsNullOrWhiteSpace(recipient.Address) || !EmailAddress.IsValidEmailAddress(recipient.Address)) {
				errors.Add($"Invalid recipient address: '{recipient.Address}'.");
			}
		}

		// Validate ReplyTo if provided
		if (message.ReplyTo?.Address is { } replyTo && !EmailAddress.IsValidEmailAddress(replyTo)) {
			errors.Add("Invalid ReplyTo address.");
		}

		// Validate attachments
		foreach (var attachment in message.Attachments ?? []) {
			if (attachment.Content is null && attachment.ContentStream is null) {
				errors.Add($"Attachment '{attachment.FileName}' must provide Content or ContentStream.");
			}

			if (string.IsNullOrWhiteSpace(attachment.ContentType)) {
				errors.Add($"Attachment '{attachment.FileName}' must provide ContentType.");
			}
		}

		return errors;

	}

	private string? ResolveTemplateId(EmailMessage message) {
		if (!string.IsNullOrWhiteSpace(message.TemplateId)) {
			return message.TemplateId;
		}

		if (!string.IsNullOrWhiteSpace(message.TemplateKey) &&
			settings.TemplateMap.TryGetValue(message.TemplateKey, out var mappedId)) {
			return mappedId;
		}

		return null;
	}

	private async Task<SendGridMessage> BuildSendGridMessageAsync(
	   EmailMessage message,
	   bool includeTo = true,
	   CancellationToken cancellationToken = default) {

		var m = new SendGridMessage {
			From = new SendGrid.Helpers.Mail.EmailAddress(message.From.Address, message.From.Name)
		};

		// ReplyTo
		if (message.ReplyTo is { } rt) {
			m.ReplyTo = new SendGrid.Helpers.Mail.EmailAddress(rt.Address, rt.Name);
		}

		// Subject & content
		if (!string.IsNullOrWhiteSpace(message.Subject)) {
			m.Subject = message.Subject;
		}

		if (!string.IsNullOrWhiteSpace(message.TextContent)) {
			m.AddContent("text/plain", message.TextContent);
		}

		if (!string.IsNullOrWhiteSpace(message.HtmlContent)) {
			m.AddContent("text/html", message.HtmlContent);
		}

		// Headers (incl. priority map)
		var headers = new Dictionary<string, string>(settings.GlobalHeaders, StringComparer.OrdinalIgnoreCase);
		foreach (var kv in message.Headers) {
			headers[kv.Key] = kv.Value;
		}

		foreach (var kv in MapPriorityHeaders(message.Priority)) {
			headers[kv.Key] = kv.Value;
		}

		// Headers and custom args are set on the message, not on a personalization: the SDK's
		// AddHeader / AddCustomArg create a personalization of their own to hold the value, and
		// that one carries no recipient.
		foreach (var (k, v) in headers) {
			m.AddGlobalHeader(k, v);
		}

		// Categories
		foreach (var cat in settings.GlobalCategories) {
			m.AddCategory(cat);
		}

		foreach (var cat in message.Categories) {
			m.AddCategory(cat);
		}

		// Custom args
		foreach (var kv in message.CustomArgs) {
			m.AddGlobalCustomArg(kv.Key, kv.Value);
		}

		// IdempotencyKey is not sent: SendGrid does not deduplicate, and as a header it would only reach the recipient.

		// Template (its data travels on each personalization)
		var templateId = this.ResolveTemplateId(message);
		if (!string.IsNullOrWhiteSpace(templateId)) {
			m.SetTemplateId(templateId);
		}

		// Attachments
		foreach (var attachment in message.Attachments ?? []) {
			if (attachment.ContentStream is not null) {
				using var ms = new MemoryStream();
				// Safety check: reset position if possible
				var stream = attachment.ContentStream;
				if (stream.CanSeek && stream.Position != 0) {
					try {
						stream.Position = 0;
					} catch (IOException ex) {
						if (logger.IsEnabled(LogLevel.Warning)) {
							logger.LogWarning("{Header}: Unable to reset stream position for attachment '{FileName}': {Error}",
								LogHeader, attachment.FileName, ex.Message);
						}
					} catch (NotSupportedException ex) {
						if (logger.IsEnabled(LogLevel.Warning)) {
							logger.LogWarning("{Header}: Stream seeking not supported for attachment '{FileName}': {Error}",
								LogHeader, attachment.FileName, ex.Message);
						}
					}
				}
				await stream.CopyToAsync(ms, cancellationToken);
				m.AddAttachment(
					attachment.FileName,
					Convert.ToBase64String(ms.ToArray()),
					attachment.ContentType,
					attachment.Disposition == EmailAttachmentDisposition.Inline ? "inline" : "attachment",
					attachment.ContentId);
			} else if (attachment.Content is not null) {
				m.AddAttachment(
					attachment.FileName,
					Convert.ToBase64String(attachment.Content),
					attachment.ContentType,
					attachment.Disposition == EmailAttachmentDisposition.Inline ? "inline" : "attachment",
					attachment.ContentId);
			}
		}

		// Sandbox
		if (settings.SandboxMode) {
			m.MailSettings ??= new MailSettings();
			m.MailSettings.SandboxMode = new SandboxMode { Enable = true };
		}

		// Recipients
		if (includeTo) {
			m.Personalizations = [
				this.CreatePersonalization(message, message.To ?? [], message.Cc ?? [], message.Bcc ?? [])
			];
		}

		// Scheduled send
		if (message.SendAt is DateTimeOffset dto) {
			m.SendAt = dto.ToUnixTimeSeconds();
		}

		return m;
	}

	// Cc and Bcc stay null when empty: the mail-send API rejects an empty array.
	private Personalization CreatePersonalization(
		EmailMessage message,
		IEnumerable<EmailAddress> to,
		IEnumerable<EmailAddress> cc,
		IEnumerable<EmailAddress> bcc) {

		var p = new Personalization {
			Tos = ToSendGridAddresses(to)
		};

		if (ToSendGridAddresses(cc) is { Count: > 0 } ccs) {
			p.Ccs = ccs;
		}

		if (ToSendGridAddresses(bcc) is { Count: > 0 } bccs) {
			p.Bccs = bccs;
		}

		if (message.TemplateData.Count > 0 && !string.IsNullOrWhiteSpace(this.ResolveTemplateId(message))) {
			p.TemplateData = message.TemplateData;
		}

		return p;
	}

	private static List<SendGrid.Helpers.Mail.EmailAddress> ToSendGridAddresses(IEnumerable<EmailAddress> addresses)
		=> [.. addresses.Select(a => new SendGrid.Helpers.Mail.EmailAddress(a.Address, a.Name))];

	private static Dictionary<string, string> MapPriorityHeaders(EmailPriority p)
		=> p switch {
			EmailPriority.High => new() { ["X-Priority"] = "1", ["X-MSMail-Priority"] = "High", ["Importance"] = "High" },
			EmailPriority.Low => new() { ["X-Priority"] = "5", ["X-MSMail-Priority"] = "Low", ["Importance"] = "Low" },
			_ => []
		};

	private async Task<EmailResult> MapResponseAsync(
		Response response,
		string primaryTo,
		CancellationToken cancellationToken) {

		var (status, retryAfter) = GetStatusAndRetryAfter(response);
		var success = status is >= 200 and < 300;
		var msgId = GetMessageId(response);
		var error = success ? null : await response.Body.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

		if (success) {
			logger.LogEmailSuccess(LogHeader, msgId, primaryTo);
		} else {
			logger.LogEmailFailure(LogHeader, status, error ?? "<no body>");
		}

		return new EmailResult {
			EmailAddress = primaryTo,
			Success = success,
			MessageId = msgId,
			ErrorMessage = error,
			Provider = "SendGrid",
			StatusCode = status,
			RetryAfter = retryAfter
		};
	}

	private static (int status, TimeSpan? retryAfter) GetStatusAndRetryAfter(Response response) {
		var status = (int)response.StatusCode;
		TimeSpan? retryAfter = null;
		if (response.Headers.TryGetValues("Retry-After", out var values)) {
			var v = values.FirstOrDefault();
			if (!string.IsNullOrWhiteSpace(v)) {
				if (int.TryParse(v, out var seconds)) {
					retryAfter = TimeSpan.FromSeconds(seconds);
				} else if (DateTimeOffset.TryParse(v, out var when)) {
					retryAfter = when - DateTimeOffset.UtcNow;
				}
			}
		}
		return (status, retryAfter);
	}

	private static string? GetMessageId(Response response)
		=> response.Headers.TryGetValues("X-Message-Id", out var values) ? values.FirstOrDefault() : null;

	// Simple retry with exponential backoff + jitter for 429/5xx
	private async Task<Response> SendWithRetryAsync(
		Func<Task<Response>> send,
		string target,
		CancellationToken cancellationToken) {
		var maxRetries = settings.MaxRetries;
		for (var attempt = 0; attempt <= maxRetries; attempt++) {
			try {
				var resp = await send();
				if ((int)resp.StatusCode == 429 || (int)resp.StatusCode >= 500) {
					if (attempt < maxRetries) {
						var (_, retryAfter) = GetStatusAndRetryAfter(resp);
						var delay = retryAfter ?? TimeSpan.FromSeconds(Math.Pow(2, Math.Min(attempt, MaxRetryBackoffExponent))) + TimeSpan.FromMilliseconds(Random.Shared.Next(JitterMinMs, JitterMaxMs));
						logger.LogRetryAttempt(
							LogHeader, (int)resp.StatusCode, target, (int)delay.TotalMilliseconds, attempt + 1, maxRetries);
						await Task.Delay(delay, cancellationToken);
						continue;
					}
				}
				return resp;
			} catch (Exception ex) when (attempt < maxRetries && !cancellationToken.IsCancellationRequested) {
				var delay = TimeSpan.FromSeconds(Math.Pow(2, Math.Min(attempt, MaxRetryBackoffExponent))) + TimeSpan.FromMilliseconds(Random.Shared.Next(JitterMinMs, JitterMaxMs));
				logger.LogExceptionRetry(ex,
					LogHeader, target, (int)delay.TotalMilliseconds, attempt + 1, maxRetries);
				await Task.Delay(delay, cancellationToken);
			}
		}

		// Final attempt – no retries left
		return await send();
	}

}