namespace Cirreum.Communications.Email;

using Cirreum.Communications.Email.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SendGrid;
using System.Text.Json;

public sealed class SendGridEmailServiceTests {

	private static readonly EmailAddress Sender = new("sender@example.com", "Sender");

	private readonly CapturingHandler _handler = new();

	private SendGridEmailService CreateService(Action<SendGridEmailInstanceSettings>? configure = null) {
		var settings = new SendGridEmailInstanceSettings {
			ApiKey = "test-key",
			DefaultFrom = Sender,
			MaxRetries = 0
		};
		configure?.Invoke(settings);
		var client = new SendGridClient(new HttpClient(this._handler), settings.ApiKey);
		return new SendGridEmailService(client, settings, NullLogger<SendGridEmailService>.Instance);
	}

	private static EmailMessage PlainMessage(params EmailAddress[] to) => new() {
		From = Sender,
		To = [.. to],
		Subject = "Subject",
		TextContent = "Body"
	};

	private static List<JsonElement> Personalizations(JsonElement body) =>
		[.. body.GetProperty("personalizations").EnumerateArray()];

	private static List<string?> ToAddresses(JsonElement personalization) =>
		[.. personalization.GetProperty("to").EnumerateArray().Select(a => a.GetProperty("email").GetString())];

	// ------------------------------ Single send ------------------------------

	[Fact]
	public async Task SendEmailAsync_OneRecipient_SendsOnePersonalizationWithThatRecipient() {
		var service = this.CreateService();

		var result = await service.SendEmailAsync(PlainMessage(new EmailAddress("to@example.com", "To")));

		result.Success.Should().BeTrue(result.ErrorMessage);
		result.MessageId.Should().Be("test-message-id");
		var personalization = Personalizations(this._handler.Bodies.Should().ContainSingle().Subject)
			.Should().ContainSingle().Subject;
		ToAddresses(personalization).Should().Equal("to@example.com");
	}

	[Fact]
	public async Task SendEmailAsync_CcAndBcc_TravelInTheSamePersonalization() {
		var service = this.CreateService();
		var message = PlainMessage(new EmailAddress("to@example.com")) with {
			Cc = [new("cc@example.com")],
			Bcc = [new("bcc@example.com")]
		};

		var result = await service.SendEmailAsync(message);

		result.Success.Should().BeTrue(result.ErrorMessage);
		var personalization = Personalizations(this._handler.Bodies.Should().ContainSingle().Subject)
			.Should().ContainSingle().Subject;
		personalization.GetProperty("cc")[0].GetProperty("email").GetString().Should().Be("cc@example.com");
		personalization.GetProperty("bcc")[0].GetProperty("email").GetString().Should().Be("bcc@example.com");
	}

	[Fact]
	public async Task SendEmailAsync_NoCcOrBcc_OmitsThoseArrays() {
		var service = this.CreateService();

		await service.SendEmailAsync(PlainMessage(new EmailAddress("to@example.com")));

		var personalization = Personalizations(this._handler.Bodies.Should().ContainSingle().Subject)
			.Should().ContainSingle().Subject;
		personalization.TryGetProperty("cc", out _).Should().BeFalse();
		personalization.TryGetProperty("bcc", out _).Should().BeFalse();
	}

	[Fact]
	public async Task SendEmailAsync_HeadersCustomArgsAndTemplateData_StillSendOnePersonalizationWithARecipient() {
		var service = this.CreateService(s => {
			s.GlobalHeaders["X-Global"] = "g";
			s.TemplateMap["welcome"] = "d-123";
		});
		var message = new EmailMessage {
			From = Sender,
			To = [new("to@example.com")],
			Subject = "Subject",
			TemplateKey = "welcome",
			TemplateData = new Dictionary<string, object> { ["first"] = "Ada" },
			Headers = new Dictionary<string, string> { ["X-Message"] = "m" },
			CustomArgs = new Dictionary<string, string> { ["tenant"] = "t1" },
			Priority = EmailPriority.High,
			IdempotencyKey = "idem-1"
		};

		var result = await service.SendEmailAsync(message);

		result.Success.Should().BeTrue(result.ErrorMessage);
		var body = this._handler.Bodies.Should().ContainSingle().Subject;
		var personalization = Personalizations(body).Should().ContainSingle().Subject;
		ToAddresses(personalization).Should().Equal("to@example.com");
		personalization.GetProperty("dynamic_template_data").GetProperty("first").GetString().Should().Be("Ada");
		body.GetProperty("template_id").GetString().Should().Be("d-123");

		var headers = body.GetProperty("headers");
		headers.GetProperty("X-Global").GetString().Should().Be("g");
		headers.GetProperty("X-Message").GetString().Should().Be("m");
		headers.GetProperty("X-Priority").GetString().Should().Be("1");
		headers.GetProperty("Idempotency-Key").GetString().Should().Be("idem-1");
		body.GetProperty("custom_args").GetProperty("tenant").GetString().Should().Be("t1");
	}

	// ----------------------- Bulk: shared message -----------------------

	[Fact]
	public async Task SendBulkEmailAsync_SharedMessage_SendsOnePersonalizationPerRecipient() {
		var service = this.CreateService();
		EmailAddress[] recipients = [new("a@example.com"), new("b@example.com"), new("c@example.com")];

		var response = await service.SendBulkEmailAsync(PlainMessage(), recipients);

		response.Results.Should().OnlyContain(r => r.Success);
		response.Results.Should().HaveCount(3);
		var personalizations = Personalizations(this._handler.Bodies.Should().ContainSingle().Subject);
		personalizations.Select(p => ToAddresses(p).Should().ContainSingle().Subject)
			.Should().Equal("a@example.com", "b@example.com", "c@example.com");
	}

	[Fact]
	public async Task SendBulkEmailAsync_SharedMessage_EveryPersonalizationHasARecipientAndTheTemplateData() {
		var service = this.CreateService(s => s.GlobalHeaders["X-Global"] = "g");
		var template = new EmailMessage {
			From = Sender,
			Subject = "Subject",
			TemplateId = "d-123",
			TemplateData = new Dictionary<string, object> { ["first"] = "Ada" },
			Headers = new Dictionary<string, string> { ["X-Message"] = "m" },
			CustomArgs = new Dictionary<string, string> { ["tenant"] = "t1" }
		};
		EmailAddress[] recipients = [new("a@example.com"), new("b@example.com")];

		var response = await service.SendBulkEmailAsync(template, recipients);

		response.Results.Should().OnlyContain(r => r.Success);
		var body = this._handler.Bodies.Should().ContainSingle().Subject;
		var personalizations = Personalizations(body);
		personalizations.Should().HaveCount(2);
		foreach (var personalization in personalizations) {
			ToAddresses(personalization).Should().ContainSingle();
			personalization.GetProperty("dynamic_template_data").GetProperty("first").GetString().Should().Be("Ada");
		}
		body.GetProperty("headers").GetProperty("X-Global").GetString().Should().Be("g");
		body.GetProperty("headers").GetProperty("X-Message").GetString().Should().Be("m");
		body.GetProperty("custom_args").GetProperty("tenant").GetString().Should().Be("t1");
	}

	[Fact]
	public async Task SendBulkEmailAsync_SharedMessage_SplitsRecipientsAcrossRequestsByBatchSize() {
		var service = this.CreateService(s => s.BulkOptions.MaxBatchSize = 2);
		EmailAddress[] recipients = [new("a@example.com"), new("b@example.com"), new("c@example.com")];

		var response = await service.SendBulkEmailAsync(PlainMessage(), recipients);

		response.Results.Should().HaveCount(3).And.OnlyContain(r => r.Success);
		this._handler.Bodies.Select(b => Personalizations(b).Count).Should().Equal(2, 1);
	}

	// -------------------- Bulk: individual messages --------------------

	[Fact]
	public async Task SendBulkEmailAsync_IndividualMessages_SendsOneRequestPerMessage() {
		var service = this.CreateService();
		EmailMessage[] messages = [
			PlainMessage(new EmailAddress("a@example.com")),
			PlainMessage(new EmailAddress("b@example.com"))
		];

		var response = await service.SendBulkEmailAsync(messages);

		response.Results.Should().HaveCount(2).And.OnlyContain(r => r.Success);
		this._handler.Bodies
			.Select(b => ToAddresses(Personalizations(b).Should().ContainSingle().Subject).Should().ContainSingle().Subject)
			.Should().BeEquivalentTo(["a@example.com", "b@example.com"]);
	}

}
