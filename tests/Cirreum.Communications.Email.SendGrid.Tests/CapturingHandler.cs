namespace Cirreum.Communications.Email;

using System.Net;
using System.Text.Json;

/// <summary>
/// Stands in for the SendGrid API: records the JSON body of each mail-send request and
/// answers 202 Accepted.
/// </summary>
internal sealed class CapturingHandler : HttpMessageHandler {

	public List<JsonElement> Bodies { get; } = [];

	/// <summary>Runs as a request arrives, before it is answered.</summary>
	public Action? OnSend { get; set; }

	protected override async Task<HttpResponseMessage> SendAsync(
		HttpRequestMessage request,
		CancellationToken cancellationToken) {

		this.OnSend?.Invoke();
		cancellationToken.ThrowIfCancellationRequested();

		var json = await request.Content!.ReadAsStringAsync(cancellationToken);
		lock (this.Bodies) {
			this.Bodies.Add(JsonDocument.Parse(json).RootElement.Clone());
		}

		var response = new HttpResponseMessage(HttpStatusCode.Accepted);
		response.Headers.Add("X-Message-Id", "test-message-id");
		return response;

	}

}
