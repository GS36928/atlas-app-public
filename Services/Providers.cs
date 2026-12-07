using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Atlas.Services;

/// <summary>Thrown for expected provider problems; the message is safe to show to the visitor.</summary>
public class ProviderException(string message, int status = 502) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>Talks to Google's Gemini API (free tier) generateContent endpoint. The key stays on the server.</summary>
public class LlmClient(HttpClient http, IConfiguration cfg)
{
    private string? Key => cfg["Gemini:ApiKey"];
    private string Model => cfg["Gemini:Model"] ?? "gemini-3.5-flash-lite";
    public bool Configured => !string.IsNullOrWhiteSpace(Key);

    public async Task<string> ChatAsync(IEnumerable<(string Role, string Content)> messages, int maxTokens, bool json, CancellationToken ct)
    {
        if (!Configured) throw new ProviderException("Gemini key not configured", 503);

        // Gemini keeps the system prompt separate and calls the assistant role "model".
        var list = messages.ToList();
        var system = string.Join("\n\n", list.Where(m => m.Role == "system").Select(m => m.Content));
        var contents = new JsonArray(list.Where(m => m.Role != "system").Select(m => (JsonNode)new JsonObject
        {
            ["role"] = m.Role == "assistant" ? "model" : "user",
            ["parts"] = new JsonArray(new JsonObject { ["text"] = m.Content })
        }).ToArray());

        var gen = new JsonObject
        {
            // Newer Gemini models may "think" first and that counts against this limit, so leave headroom.
            ["maxOutputTokens"] = maxTokens + 1024,
            ["temperature"] = 0.6
        };
        if (json) gen["responseMimeType"] = "application/json";

        var body = new JsonObject { ["contents"] = contents, ["generationConfig"] = gen };
        if (!string.IsNullOrWhiteSpace(system))
            body["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = system }) };

        using var req = new HttpRequestMessage(HttpMethod.Post,
            $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(Model)}:generateContent")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        req.Headers.Add("x-goog-api-key", Key);

        using var res = await http.SendAsync(req, ct);
        if (res.StatusCode == HttpStatusCode.TooManyRequests)
            throw new ProviderException("The AI is busy right now (free-tier limit). Please try again in a few seconds.", 429);
        if (!res.IsSuccessStatusCode)
            throw new ProviderException($"Gemini error {(int)res.StatusCode}. Check the Gemini key and model name.", 502);

        var root = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct));
        var parts = root?["candidates"]?[0]?["content"]?["parts"]?.AsArray();
        var text = parts is null ? null : string.Concat(parts
            .Where(x => x?["thought"]?.GetValue<bool>() != true)
            .Select(x => x?["text"]?.GetValue<string>() ?? ""));
        if (string.IsNullOrWhiteSpace(text)) throw new ProviderException("The AI returned an empty answer. Try again.", 502);
        return text.Trim();
    }
}

/// <summary>Deepgram pre-recorded speech-to-text and Aura text-to-speech. mip_opt_out=true on every request.</summary>
public class DeepgramClient(HttpClient http, IConfiguration cfg)
{
    private string? Key => cfg["Deepgram:ApiKey"];
    private string SttModel => cfg["Deepgram:SttModel"] ?? "nova-3";
    private string TtsModel => cfg["Deepgram:TtsModel"] ?? "aura-2-thalia-en";
    public bool Configured => !string.IsNullOrWhiteSpace(Key);

    /// <summary>Returns the transcript and the audio length in seconds (as measured by Deepgram, not the browser).</summary>
    public async Task<(string Text, double Seconds)> TranscribeAsync(byte[] audio, string contentType, CancellationToken ct)
    {
        if (!Configured) throw new ProviderException("Deepgram key not configured", 503);

        var url = $"https://api.deepgram.com/v1/listen?model={SttModel}&language=en-US&smart_format=true&mip_opt_out=true";
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(audio) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Token", Key);
        // Browsers send e.g. "audio/webm;codecs=opus"; Deepgram only needs the base type (and detects the rest).
        req.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType.Split(';')[0]);

        using var res = await http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode)
            throw new ProviderException($"Deepgram speech-to-text error {(int)res.StatusCode}. Check the Deepgram key.", 502);

        var root = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct));
        var text = root?["results"]?["channels"]?[0]?["alternatives"]?[0]?["transcript"]?.GetValue<string>() ?? "";
        var seconds = root?["metadata"]?["duration"]?.GetValue<double>() ?? 0;
        return (text.Trim(), seconds);
    }

    /// <summary>Returns MP3 bytes of the spoken text.</summary>
    public async Task<byte[]> SpeakAsync(string text, CancellationToken ct)
    {
        if (!Configured) throw new ProviderException("Deepgram key not configured", 503);
        if (text.Length > 1900) text = text[..1900];   // Deepgram's per-request text limit is 2000 characters

        var url = $"https://api.deepgram.com/v1/speak?model={TtsModel}&encoding=mp3&mip_opt_out=true";
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { text }), Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Token", Key);

        using var res = await http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode)
            throw new ProviderException($"Deepgram text-to-speech error {(int)res.StatusCode}. Check the Deepgram key.", 502);
        return await res.Content.ReadAsByteArrayAsync(ct);
    }

    /// <summary>Rough speaking time (~15 characters per second) used for metering the synthesized voice.</summary>
    public static double EstimateSpeechSeconds(string text) => Math.Max(1, text.Length / 15.0);
}
