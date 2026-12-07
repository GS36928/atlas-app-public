# Atlas prototype

A small demo site for **Atlas**, an AI phone receptionist for US businesses (English only).
One ASP.NET Core minimal-API project (**net10.0**). The pages are plain HTML/CSS/JS in `wwwroot/`.

| Path | What it does |
|---|---|
| `/` | Landing, plus the builder, signup, and call sections |
| `/builder`, `/signup`, `/call` | Same home page, scrolled to that section |
| `/dashboard` | Trial usage, agent, callback requests |
| `/contact-sales` | Contact Sales form |
| `/privacy` | Privacy Policy |
| Older `#home`, `#builder`, `#signup`, `#call`, `#dashboard`, `#upgrade` hashes redirect to the paths above |

## Run it (Windows PowerShell)

Needs the .NET 10 SDK (`dotnet --version` should print 10.x).

```powershell
cd path\to\atlas-prototype
dotnet user-secrets set "Deepgram:ApiKey" "YOUR_DEEPGRAM_KEY"
dotnet user-secrets set "Gemini:ApiKey" "YOUR_GEMINI_KEY"
dotnet run
```

Then open **http://localhost:5090** (Chrome or Edge; allow the microphone when asked).

Keys live in User Secrets (outside this folder) and are read only by the server. They are never sent to the browser.
Without keys the site still runs: the Builder shows a clearly-labeled **offline example** and the Test call page says "Not configured: add keys".
After adding keys, stop (Ctrl+C) and `dotnet run` again.

Get keys: Deepgram (https://console.deepgram.com, new accounts get a one-time free credit) and Gemini (https://aistudio.google.com/apikey, free tier).

## Limits (all in `appsettings.json`, section `Trial`)

| Setting | Default | Meaning |
|---|---|---|
| `CapSecondsPerVisitor` | 600 | Free trial audio per visitor (cookie id). Counts the caller's speech (measured by Deepgram) plus the agent's voice (estimated) |
| `MaxConcurrentCalls` | 40 | More than this -> "all test lines are busy" |
| `GlobalMinutesGuard` | 2500 | Total trial minutes across everyone; at this point trials pause so the Deepgram credit is not exceeded |
| `MaxBuildsPerVisitor` | 10 | Protects the small Gemini free quota |

Other settings: `Gemini:Model` (default `gemini-3.5-flash-lite`), `Deepgram:SttModel` (`nova-3`), `Deepgram:TtsModel` (`aura-2-thalia-en`).
All Deepgram requests send `mip_opt_out=true` (opt out of Deepgram's model-improvement program).

## Good to know

- State (visitors, minutes, drafts) is **in memory**. Restarting the app resets everyone.
- Limits are tracked per visitor by cookie, so clearing cookies gives a fresh trial. Fine for a prototype, not for production.
- **Gemini free tier has per-minute limits** for the whole key, so many testers at once will see "AI is busy, try again". Free-tier prompts may be used by Google to improve its models.
- Voice is hands-free but turn-based: it sends after you pause, and it doesn't listen while the agent is speaking, so you can't interrupt it. Use headphones for best results.
- No real auth, no payments or checkout, no database. Business plans go through Contact Sales.
- Callback requests are stored only in `App_Data/callbacks.json` on this machine. Nothing is sent as an SMS, email, or phone call.

## Files

```
Atlas.csproj            project (net10.0, UserSecretsId)
Program.cs              all API endpoints
Services/Guardrails.cs  the locked rules appended to every agent
Services/State.cs       visitors, active calls, global limits
Services/Providers.cs   Gemini + Deepgram HTTP clients
appsettings.json        model names and trial limits
Properties/launchSettings.json   fixed URL http://localhost:5090
wwwroot/index.html, style.css, app.js
```
