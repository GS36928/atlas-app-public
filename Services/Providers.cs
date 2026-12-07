using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Atlas.Services;

/// <summary>Thrown for expected provider problems; the message is always safe to show to the visitor.</summary>
public class ProviderException(string message, int status = 502) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>Talks to Google's Gemini API generateContent endpoint. The key stays on the server. Retries transient failures, then a fallback model.</summary>
public class LlmClient(HttpClient http, IConfiguration cfg)
{
    public const string BusyMessage = "Our AI is busy right now - please try again in a few seconds.";
    public const string GenericMessage = "Something went wrong on our side - please try again.";

    private string? Key => cfg["Gemini:ApiKey"];
    private string Model => cfg["Gemini:Model"] ?? "gemini-3.5-flash-lite";
    private string FallbackModel => cfg["Gemini:FallbackModel"] ?? "gemini-2.0-flash";
    public bool Configured => !string.IsNullOrWhiteSpace(Key);

    public async Task<string> ChatAsync(IEnumerable<(string Role, string Content)> messages, int maxTokens, bool json, CancellationToken ct)
    {
        if (!Configured) throw new ProviderException(GenericMessage, 503);

        var list = messages.ToList();
        var system = string.Join("\n\n", list.Where(m => m.Role == "system").Select(m => m.Content));
        var contents = new JsonArray(list.Where(m => m.Role != "system").Select(m => (JsonNode)new JsonObject
        {
            ["role"] = m.Role == "assistant" ? "model" : "user",
            ["parts"] = new JsonArray(new JsonObject { ["text"] = m.Content })
        }).ToArray());

        var gen = new JsonObject
        {
            ["maxOutputTokens"] = maxTokens + 1024,
            ["temperature"] = 0.6
        };
        if (json) gen["responseMimeType"] = "application/json";

        var body = new JsonObject { ["contents"] = contents, ["generationConfig"] = gen };
        if (!string.IsNullOrWhiteSpace(system))
            body["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = system }) };
        var payload = body.ToJsonString();

        var models = new List<string> { Model };
        if (!string.IsNullOrWhiteSpace(FallbackModel) &&
            !string.Equals(FallbackModel, Model, StringComparison.OrdinalIgnoreCase))
            models.Add(FallbackModel);

        bool sawBusy = false;
        foreach (var model in models)
        {
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                var (status, text) = await SendGeminiAsync(model, payload, ct);
                if (status == 200 && !string.IsNullOrWhiteSpace(text)) return text.Trim();
                if (status is 400 or 401 or 403 or 404)
                {
                    // Auth or model-name problems: do not leak details to the visitor; try the fallback once, then stop.
                    break;
                }
                if (status is 0 or 408 or 429 or 500 or 502 or 503 or 504) sawBusy = true;
                if (attempt < 3) await Task.Delay(300 * attempt, ct);
            }
        }
        throw new ProviderException(sawBusy ? BusyMessage : GenericMessage, sawBusy ? 503 : 502);
    }

    private async Task<(int Status, string? Text)> SendGeminiAsync(string model, string payload, CancellationToken ct)
    {
        var errorId = "E" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post,
                $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            req.Headers.Add("x-goog-api-key", Key);
            using var res = await http.SendAsync(req, ct);
            var code = (int)res.StatusCode;
            if (!res.IsSuccessStatusCode)
            {
                Console.WriteLine($"[{errorId}] Gemini HTTP {code} model={model}");
                return (code, null);
            }
            var root = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct));
            var parts = root?["candidates"]?[0]?["content"]?["parts"]?.AsArray();
            var text = parts is null ? null : string.Concat(parts
                .Where(x => x?["thought"]?.GetValue<bool>() != true)
                .Select(x => x?["text"]?.GetValue<string>() ?? ""));
            if (string.IsNullOrWhiteSpace(text))
            {
                Console.WriteLine($"[{errorId}] Gemini empty body model={model}");
                return (502, null);
            }
            return (200, text);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Console.WriteLine($"[{errorId}] Gemini timeout model={model}");
            return (0, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
        {
            Console.WriteLine($"[{errorId}] Gemini {ex.GetType().Name} model={model}");
            return (0, null);
        }
    }
}

/// <summary>Deepgram pre-recorded speech-to-text and Aura text-to-speech. mip_opt_out=true on every request. Retries transient connect failures.</summary>
public class DeepgramClient(HttpClient http, IConfiguration cfg)
{
    public const string DroppedMessage = "The voice connection dropped. Please start a new call.";
    public const string StartFailedMessage = "We couldn't start the call. Please try again in a few seconds.";
    public const string GenericMessage = "Something went wrong on our side - please try again.";

    private string? Key => cfg["Deepgram:ApiKey"];
    private string SttModel => cfg["Deepgram:SttModel"] ?? "nova-3";
    private string TtsModel => cfg["Deepgram:TtsModel"] ?? "aura-2-thalia-en";
    public bool Configured => !string.IsNullOrWhiteSpace(Key);

    public async Task<(string Text, double Seconds)> TranscribeAsync(byte[] audio, string contentType, CancellationToken ct)
    {
        if (!Configured) throw new ProviderException(GenericMessage, 503);
        var url = $"https://api.deepgram.com/v1/listen?model={SttModel}&language=en-US&smart_format=true&mip_opt_out=true";
        var (ok, bytes) = await SendDeepgramAsync("stt", url, () =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(audio) };
            req.Headers.Authorization = new AuthenticationHeaderValue("Token", Key);
            req.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType.Split(';')[0]);
            return req;
        }, ct);
        if (!ok || bytes is null) throw new ProviderException(DroppedMessage, 502);
        try
        {
            var root = JsonNode.Parse(Encoding.UTF8.GetString(bytes));
            var text = root?["results"]?["channels"]?[0]?["alternatives"]?[0]?["transcript"]?.GetValue<string>() ?? "";
            var seconds = root?["metadata"]?["duration"]?.GetValue<double>() ?? 0;
            return (text.Trim(), seconds);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[E{Guid.NewGuid():N}] Deepgram stt parse {ex.GetType().Name}");
            throw new ProviderException(DroppedMessage, 502);
        }
    }

    public async Task<byte[]> SpeakAsync(string text, CancellationToken ct)
    {
        if (!Configured) throw new ProviderException(GenericMessage, 503);
        if (text.Length > 1900) text = text[..1900];
        var url = $"https://api.deepgram.com/v1/speak?model={TtsModel}&encoding=mp3&mip_opt_out=true";
        var json = JsonSerializer.Serialize(new { text });
        var (ok, bytes) = await SendDeepgramAsync("tts", url, () =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Token", Key);
            return req;
        }, ct);
        if (!ok || bytes is null || bytes.Length == 0) throw new ProviderException(DroppedMessage, 502);
        return bytes;
    }

    private async Task<(bool Ok, byte[]? Body)> SendDeepgramAsync(string op, string url, Func<HttpRequestMessage> make, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var errorId = "E" + Guid.NewGuid().ToString("N")[..8];
            try
            {
                using var req = make();
                using var res = await http.SendAsync(req, ct);
                var code = (int)res.StatusCode;
                if (res.IsSuccessStatusCode) return (true, await res.Content.ReadAsByteArrayAsync(ct));
                Console.WriteLine($"[{errorId}] Deepgram {op} HTTP {code}");
                if (code is 400 or 401 or 403 or 404) return (false, null);
                if (attempt < 3 && code is 408 or 429 or 500 or 502 or 503 or 504)
                    await Task.Delay(300 * attempt, ct);
                else if (attempt >= 3) return (false, null);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                Console.WriteLine($"[{errorId}] Deepgram {op} timeout");
                if (attempt < 3) await Task.Delay(300 * attempt, ct);
                else return (false, null);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
            {
                Console.WriteLine($"[{errorId}] Deepgram {op} {ex.GetType().Name}");
                if (attempt < 3) await Task.Delay(300 * attempt, ct);
                else return (false, null);
            }
        }
        return (false, null);
    }

    /// <summary>Rough speaking time (~15 characters per second) used for metering the synthesized voice.</summary>
    public static double EstimateSpeechSeconds(string text) => Math.Max(1, text.Length / 15.0);
}
