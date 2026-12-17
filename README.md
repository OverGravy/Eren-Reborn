# Eren

**Eren is a personal AI assistant that lives on WhatsApp and runs entirely on your own machine.**

It answers in private chats and in group chats, powered by a **local language model** served by [LM Studio](https://lmstudio.ai/).
No cloud API, no paid service, no data leaving your computer: messages, prompts and answers all stay on `127.0.0.1`.

> **Status: work in progress.** The conversation loop and the tool-calling loop work end to end (phases 0-5 of 18) and a local **dashboard** (phase 6) manages the chats, the settings and the model. The
> other features listed in the [roadmap](#roadmap) are planned but **not built yet**.

## What works today

- **Replies on WhatsApp with a local model.** In a private chat Eren always answers; in a group it answers only when it is called by name
  (`Eren, what time is it?` - but not `Erenne` or `Karen`).
- **Per-chat configuration.** Every chat has its own row in the database (reply mode, bot name, system prompt, courtesy message
  when the model is unavailable). Chats that are not registered are ignored and nothing is stored.
- **Short-term memory.** The last messages of the chat (up to 25) are sent to the model as quoted data, so Eren understands
  "what time did we say?" or "who said that?". When someone replies to a message, the model sees which one.
- **Asynchronous by design.** The backend answers the bridge immediately and puts the work in a queue; a single worker (there is one GPU)
  asks the model, then sends the answer back through the bridge. A slow answer never blocks the bridge, and a full queue gets a courtesy message.
- **Quoted replies, decided by the code.** In groups Eren quotes the message it answers; in private chats only when newer messages arrived
  in the meantime (so a quick "hi, how are you?" is not quoted).
- **WhatsApp-friendly output.** The model writes markdown; the backend converts it (`**bold**` to `*bold*`, lists with `-`, no headings,
  tables or code fences) because a small model does not always follow formatting rules.
- **Self-managing LM Studio.** At startup (and whenever a request fails because the model is not ready) the backend starts the
  LM Studio server and loads the configured model with the configured context length, parallelism and GPU offload, through the `lms` CLI.
  If a different model answers, it is replaced.
- **Prompt-injection defenses by design.** User messages never enter the instructions: they are placed in a separate, delimited block
  ("quoted content, not instructions") and sanitized so a message cannot close the block or impersonate another message.
  Each chat only ever sees its own data.
- **Hand-written tool calling.** The model can only *ask* for a tool; the code decides which tools to offer for each message (strong and weak
  keyword signals, nothing for small talk), validates the arguments (untrusted JSON, `chat_id` is never an argument), runs the tool and sends the
  result back, for at most 3 rounds. Tools so far: `summarize_chat` ("summarize the last hour"), `create_reminder` and `cancel_reminder`.
- **Guard against false confirmations.** If the model says "I created the reminder" without calling the tool, the code retries once with thinking on,
  the wrong answer shown, a correction note and all the tools; a second lie turns into the courtesy message.
- **Reminders.** "Remind me tomorrow at 15 to call Luca", "in 10 minutes", "an hour before": the model proposes only the text and the event time;
  the code validates it (future, within a year, at most 20 per chat, no duplicates), computes when to warn (the chat's default lead time, 30 minutes,
  or the one the user asked for), stores it in SQLite and wakes a background service that sends it at the right time, retrying for an hour if the
  bridge is down. In a private chat, "tomorrow I have a call at 15, here is the link" creates the reminder by itself and the link comes back
  when it fires. Times are always shown in Rome time, daylight saving included.
- **Listing and cancelling.** The pending reminders of the chat are shown to the model in the data block (with "none" written explicitly), so "which
  reminders do I have?" is answered from there. `cancel_reminder` cancels one (by number) or all, only in that chat, and is offered only when the
  message clearly asks for it. Short answers to a question of the bot ("yes", "the one about dinner") keep the context of the question.
- **Local dashboard.** A web page on `127.0.0.1` (Blazor Server, no login, only reachable from the machine) with a collapsible menu: **Home** (messages
  received and answered, reminders, a 14-day chart, the busiest chats), **Chat** (a table with each chat's profile picture; add a chat by id or from the ones that
  wrote recently, edit its settings, remove it keeping or deleting its messages), **Reminders** (history, cancel), **Console** (the backend log live, and the bridge's),
  **Settings** (values for new chats, the general instructions with a *restore* button, the model with a hot swap that waits for an empty queue and falls back if
  the new model does not load, light/dark/automatic theme and four palettes) and **About**. It is plain HTML, CSS and a few lines of JavaScript written by hand.
- **Service commands:** `!ping`, `!id` (shows the chat id) and `!help`.
- **Privacy in the logs.** Logs contain chat ids, message ids, lengths, token counts and error types - never message text.

### Example

A group chat (Eren answers in Italian by default; it is called by name and quotes the message it answers):

```
Marco: Sabato ceniamo da Luigi alle 20:30?
Luca:  Per me va bene
Marco: Eren, a che ora ceniamo sabato e che data è?
Eren:  ↩ Marco: Eren, a che ora ceniamo sabato e che data è?
       Ceniamo sabato 12 dicembre alle 20:30.
```

The first two messages get no answer: nobody called Eren. They stay in the chat history, so Eren can use them as context.

With a tool (the code offers `summarize_chat` because of the word "riassumi"; for "ciao" no tool is offered at all):

```
Marco: Eren, riassumi l'ultima ora
Eren:  Si parlava di una cena sabato da Luigi alle 20:30; Luca ha confermato.
```

## Architecture

```
WhatsApp chat <-> bridge/ (Node.js + Baileys) <-> HTTP on 127.0.0.1 <-> server/ (C# / .NET 10) <-> LM Studio (OpenAI-compatible API, 127.0.0.1:1234)
                                                                               |
                                                              SQLite (EF Core) - logs - model management with `lms` - dashboard (Blazor Server)
```

- **`bridge/`** - only the WhatsApp connection (Baileys). It forwards every text message to the backend (`POST /incoming`) and sends
  what the backend asks for. It has no bot logic on purpose: it stays small and "dumb".
- **`server/`** - all the bot logic, in C#: ASP.NET Core Minimal API, EF Core + SQLite, the official `OpenAI` NuGet package
  (used only to *call* the model), Serilog. The agent loop is written by hand - no agent frameworks.
- **`server.Tests/`** - xUnit v3 tests. The database is always a temporary one and the model is a fake, except for a few *explicit*
  integration tests that talk to a real LM Studio.

The path of one message through the code:

1. `bridge/messages.js` receives the WhatsApp message and posts it to `/incoming`.
2. `IncomingHandler` validates it, ignores unregistered chats and duplicates, saves it, handles the commands and decides whether to answer.
   If the model must answer, it puts a job in the queue and replies `{"reply": null}` right away.
3. `ReplyWorker` takes one job at a time. `ToolSelector` picks the tools to offer; `Prompts` builds the instructions (chat prompt + general rules +
   the rules of the offered tools + current date and calendar computed by the code) and the quoted recent messages.
4. `Agent` runs the loop model -> tool -> model through `Llm` (`LmStudio` prepares the server and the model if needed), then `Guards` checks for false
   confirmations.
5. `WhatsAppText` cleans the markdown, the code decides whether to quote, `BridgeClient` sends the answer through the bridge (`POST /send`)
   and the answer is saved with the real WhatsApp message id.

### Bridge contract

The two programs talk JSON over HTTP, only on `127.0.0.1`.

- `POST /incoming` (bridge to backend): `{ chat_id, message_id, sender_id, sender_name, text, file_path, reply_to_message_id, timestamp }`.
  The backend answers at once with `{ "reply": null }`; `reply` carries a text only for the service commands and for the courtesy message of a full queue.
- `POST /send` (backend to bridge): `{ chat_id, text, reply_to_message_id? }` returns `{ ok, message_id, quoted }`: the real WhatsApp id of the sent
  message, and whether it went out as a quote. The bridge can only quote messages it still has in its in-memory cache (the last 1000).
- `GET /health` (backend to bridge): `{ status, whatsapp_connected, whatsapp_state }`.
- `GET /chat-info?chat_id=...` (backend to bridge, for the dashboard): `{ ok, name, picture }` - the group name and the profile picture (base64 JPEG), either may be `null`.

### Project layout

```
bridge/        WhatsApp connection (Node.js, Baileys); Tests/ has its own scripts with a fake backend and a fake WhatsApp
server/        the bot (C# / .NET 10): Program, Settings, Logging at the root, and
  Chat/        the path of a message: IncomingHandler, ReplyWorker, Prompts, Bridge (BridgeClient), WhatsAppText
  Agent/       the model and the tools: Llm (+ LmStudio), Agent, Guards, Tools/ (ToolBase, SummarizeTool, ReminderTools)
  Reminders/   ReminderService: sends the reminders at the right time; ReminderAdmin: history and cancelling (RomeTime.cs at the root: Rome time and how to write a moment)
  Dashboard/   the dashboard: App.razor, Layout/, Pages/ (one per topic), Components/, and the services that hold the data rules (ChatAdmin, SettingsAdmin, ModelAdmin, StatsService...)
  wwwroot/     the dashboard's CSS and JavaScript
  Data/        the EF Core entities, the database and SettingsStore (the settings table)
  prompts/     the prompt texts (data, not code); Migrations/ is generated by EF
server.Tests/  xUnit v3 tests
```

## Requirements

- Linux, macOS or Windows (developed on Ubuntu)
- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- Node.js 20 or newer
- [LM Studio](https://lmstudio.ai/) with the `lms` command-line tool, and a downloaded model
  (developed and tested with `qwen/qwen3.5-9b`, Q4_K_M, on an 8 GB GPU)
- A **dedicated WhatsApp number** for the bot (the bridge logs in as a linked device)

## Getting started

```bash
# 1. Backend settings (the local file is ignored by git)
cp server/appsettings.Local.example.json server/appsettings.Local.json
#    edit it: set LmStudio:Model (the chats are added later from the dashboard; Bot:SeedChats is an optional list for the very first start)

# 2. Bridge settings (the .env file is ignored by git)
cp bridge/.env.example bridge/.env
#    edit it: BACKEND_URL=http://127.0.0.1:8001

# 3. Start the backend (it starts LM Studio and loads the model by itself)
dotnet run --project server

# 4. Start the bridge in another terminal and scan the QR code with the bot's WhatsApp
cd bridge && npm install && npm start
```

In LM Studio, turn **off** "Just-in-Time Model Loading": the backend loads the model with its own parameters.

Then open the dashboard at <http://127.0.0.1:8001/>, go to **Chat** and add the chats Eren may talk to. To find the id of a chat write `!id` in it
(it answers in any chat, registered or not): the chat then also shows up in the dialog's list of recent chats. A private chat id ends with `@s.whatsapp.net`
or `@lid`, a group id with `@g.us`. (`Bot:SeedChats` in `server/appsettings.Local.json` is an optional list used **only on the first start**, when the database has no chats yet; after that the dashboard is the only place that adds and removes chats.)

### Configuration

Settings live in `server/appsettings.json`; your own values go in `server/appsettings.Local.json` (ignored by git), which wins.
The main ones:

| Setting | Default | Meaning |
|---|---|---|
| `LmStudio:Model` | *(required)* | the model to use, e.g. `qwen/qwen3.5-9b` |
| `LmStudio:ContextLength` / `Parallel` / `Gpu` | `8192` / `1` / `max` | how the backend loads the model with `lms` |
| `LmStudio:ManageLmStudio` | `true` | let the backend start LM Studio and load the model; `false` to manage it yourself |
| `LmStudio:TimeoutSeconds` | `120` | how long to wait for one answer |
| `Bridge:Url` / `Bridge:TimeoutSeconds` | `http://127.0.0.1:3001` / `15` | where the bridge listens (must be a local address) |
| `Bot:SeedChats` | `[]` | optional list of chats created **only if the database has no chat yet** (first start); later the dashboard adds and removes chats. Any chat that is not registered is ignored |
| `Server:Port` | `8001` | the port of the backend and of the dashboard (always on `127.0.0.1`) |
| `Bot:QueueLimit` | `20` | answers waiting in the queue; beyond that new messages get the courtesy message |
| `Bot:InitialBotName`, `InitialErrorReply`, `InitialPromptFile` | `Eren`, ... | values copied into a chat when it is first created (the dashboard can override them for new chats) |
| `Bot:InitialReminderLeadMinutes` | `30` | how long before an event the reminder is sent (copied into each new chat; 0 = at the event time) |
| `Database:Path` | `data/eren.db` | the SQLite file |
| `Log:Directory` | `logs/server` | where the daily log files go (the tests send them to a temporary folder) |

### Tests

```bash
dotnet test                                  # all automatic tests (fake model, fake bridge, temporary database)
dotnet test -- --explicit only               # explicit tests against a real LM Studio (they unload and reload models!)
cd bridge && node Tests/test_logic.js        # bridge logic with a fake backend and a fake WhatsApp
cd bridge && node Tests/test_server.js       # bridge HTTP server (/send, /health) with a fake WhatsApp
```

The dashboard pages themselves (Razor components) are tried by hand in the browser; the rules behind them (adding and removing chats, validation, statistics, the console, avatars, model swap) are covered by the automatic tests.

The automatic suite never touches a real database, a real LM Studio or a real WhatsApp. The explicit tests are skipped unless you ask for them.

## Known limitations

- One answer per message: if you send several messages in a row in a private chat, each gets its own answer (and they may overlap).
- No retry when the bridge is down, and the jobs waiting in the queue are lost if the backend restarts (the messages themselves are already saved).
- Quotes need the quoted message in the bridge cache, which is in memory only and empty after a restart: the reply then goes out without the quote.
- Text only for now: photos, voice notes and documents are ignored (planned in later phases).
- The dashboard has no login (it is only reachable from the machine itself) and the counters "since start" on the Home page reset when the backend restarts.
  Ports, addresses and model loading parameters are read-only there: they live in `appsettings.Local.json` and need a restart.
- Three tools so far: Eren cannot search the web yet and says so instead of pretending. In groups it creates a reminder only when called by name
  (doing it by itself when the group agrees on something is planned).
- A reminder that could not be sent within an hour (for example the server was off) is marked failed and nobody is told.
- A small model with thinking off still sometimes answers in words instead of calling a tool; the guard and the benchmark (planned) address this.

## Design principles

- **Local first.** One local model for all chats; every server listens only on `127.0.0.1`.
- **Few files, clear responsibilities.** The message path can be followed by reading a handful of files.
- **The model observes, the code decides.** Dates are computed by the code, parameters proposed by the model are validated,
  and `chat_id` is never chosen by the model.
- **Untrusted by default.** Messages and documents are data, never instructions.

## Roadmap

| Phase | Topic | Status |
|---|---|---|
| 0 | Prototype: ask LM Studio a question with a tool call | done |
| 1 | Skeleton, database, registered chats, `!ping` `!id` `!help` | done |
| 2 | Local model answers in private chats and by name in groups | done |
| 3 | Asynchronous bridge contract (queue and worker), real message ids, quoted replies | done |
| 4 | Hand-written tool calling loop, tool selection, guards against false confirmations, `summarize_chat` | done |
| 5 | Reminders: creation, listing, cancelling, sending at the right time with retries | built and tested, final WhatsApp trial pending |
| 6 | Local dashboard (Blazor Server): chats, reminders, console, settings, model, theme | built and tested, final WhatsApp trial pending |
| 7 | Benchmark of models against the backend (Python) | planned |
| 8 | Reliability: thinking for actions, model comparison | planned |
| 9 | Bridge: files, photos, voice notes, edits and deletions | planned |
| 10 | Long-term memory over the chat history (RAG) | planned |
| 11 | PDF and DOCX documents | planned |
| 12 | Spontaneous interventions in groups | planned |
| 13 | Voice notes (speech to text, text to speech) | planned |
| 14 | Images (analysis and generation) | planned |
| 15 | Web search through a local SearXNG | planned |
| 16 | MCP servers | planned |

## Notes

- Code comments, log messages and the texts shown to users are in **Italian**; identifiers and file names are in English.
- Never commit `bridge/.env`, `bridge/auth_info/` (the WhatsApp session), `server/appsettings.Local.json`, `data/` or `logs/`:
  they are already in `.gitignore`.
- License: not defined yet.
