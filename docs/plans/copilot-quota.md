# Copilot quotas — implementation plan (PR A)

> Scaffolding for the fork: this file is not part of the upstream change and is dropped from the final PR.
> Upstream target: `ersinkoc/phonebox`, base `main`. One provider, one pull request.

## Why

`Copilot` is missing from both provider lists: the `AI quotas` widget choices
(`agent/PhoneBox.Agent/widgets.json`, `quotas` / `codexbar` / `quotaring`) and **Tracked AI services**
(`agent/PhoneBox.Agent/settings.html:1076`), backed by the id whitelist in `Config.cs:1046`.

Unlike OpenCode (#459, closed as not planned), Copilot publishes a real limit with a reset date: the monthly
**premium requests**. The panel already renders any provider the agent reports — the widget inspector merges
`/api/quotas` into its Providers list (`settings.html:2518`), and the card falls back to a neutral style for an
unknown id (`android/app/src/main/assets/www/widgets/basic.js:583`) — so the work is the local source, not the UI.

## Data source

```
GET https://api.github.com/copilot_internal/user
Authorization: token <github token>
Accept: application/json
Editor-Version: vscode/1.96.2
Editor-Plugin-Version: copilot-chat/0.26.7
User-Agent: GitHubCopilotChat/0.26.7
X-Github-Api-Version: 2025-04-01
```

Same endpoint and headers as CodexBar's Copilot provider (`docs/copilot.md` there), and the same one
`gh api /copilot_internal/user` reaches.

| Reply field | Becomes |
|---|---|
| `quota_snapshots.premium_interactions.percent_remaining` | `QuotaLimit.Percent` = `100 - percent_remaining`, label `Premium requests` |
| `quota_snapshots.premium_interactions.quota_reset_date` (ISO 8601 or `YYYY-MM-DD`) | `QuotaLimit.ResetsAt`; `WindowSec` = reset − now when both are known |
| `quota_snapshots.chat` | second limit (`monthly` chat), optional |
| `quota_snapshots.*.unlimited == true` | limit kept with `Percent` 0 and an `Extra` note, never a fake 100 % |
| `copilot_plan` / `access_type_sku` | `QuotaProvider.Plan` (`Copilot Pro`, `Copilot Business`, …) |
| `access_type_sku: "subscription_ended"` | `Error: "Copilot subscription ended"` |

`completions` is deliberately ignored: GitHub can report the same pool under more than one snapshot key.

## Token discovery (read-only, in this order)

1. `~/.config/github-copilot/apps.json`, then `hosts.json` — `{"github.com": {"oauth_token": "ghu_…"}}`
   (VS Code Copilot extension).
2. `gh auth token` — `ToolProcess.Find("gh")` + `ArgumentList`, 5 s budget, no shell. Covers CLI-only setups.

The token is never refreshed, never logged, and never reaches the phone: `QuotaProvider` carries no credential and
`ToPublic()` is untouched.

## Behaviour

Copy `QuotaMonitor.Grok.cs` — the existing provider with the same shape (read → parse → keep last good):

- `IsCopilotEnabled()` = `Config.ShowProviderQuota("copilot")`: only polls while an **enabled page** shows Copilot
  (a Quotas / CodexBar / Quota ring widget, or a Clock status line). No page, no file read, no request.
- 180 s healthy interval; `Retry-After` honoured on 429; exponential backoff capped at 30 min on failures;
  3 offline retries, then keep the last reading with its age.
- 401 → keep the last good reading and say `Copilot did not accept the sign-in`; retry in 60 s.
- Unknown payload → `Copilot sent a quota reply this version doesn't recognize`, retry in 15 min.

## Files

| File | Change |
|---|---|
| `agent/PhoneBox.Agent/CopilotQuota.cs` (new, ~150 lines) | token discovery, `FetchAsync`, pure `Parse`/`Plan` helpers, `AuthKind` like `GrokQuota` |
| `agent/PhoneBox.Agent/QuotaMonitor.Copilot.cs` (new, ~130 lines) | tick, gate, backoff, `KeepCopilot` |
| `agent/PhoneBox.Agent/QuotaMonitor.cs:263` | `copilot` in the core id list of `Snapshot()` |
| `agent/PhoneBox.Agent/Config.cs:1046`, `:1633` | whitelist and `CodexBarConfig.Providers` default |
| `agent/PhoneBox.Agent/settings.html` | `cb_copilot` checkbox + `bindCodexBar()` (≈4823), `ALL_PROVIDERS` (1606), short hint reusing existing `s.quotas.*` keys |
| `agent/PhoneBox.Agent/widgets.json` | `["copilot","Copilot"]` choice in `quotas`, `codexbar`, `quotaring` |
| `android/app/src/main/assets/www/main.js:794`, `:1118` | `ALL_PROVIDERS`, `Q_STYLE.copilot` (colour `#a371f7`, logo `◕`) |
| `android/app/src/main/assets/www/i18n.js` | one new hint key, English block only (`locale-*.js` parity is what `tools/check-release.py` enforces) |
| `agent/PhoneBox.Agent.Tests/CopilotQuotaTests.cs` (new) | paid plan, `unlimited`, `subscription_ended`, 401, malformed JSON, reset parsing |
| `agent/PhoneBox.Agent.Tests/ConfigTests.cs` | follows an enabled page only |

## Verification

```sh
python3 tools/check-release.py
dotnet test agent/PhoneBox.Agent.Tests      # no test may touch the network: fake HttpMessageHandler only
cd android && ./gradlew assembleDebug
curl -s localhost:8765/api/quotas | jq '.providers[].id'   # lists copilot, with an error when no token exists
```

The provider must appear in the widget inspector's Providers list on its own — that is the check that the six id
lists were all updated.

## Docs

- `docs/GUIDE.md` § quotas: what Copilot shows, which sign-in it uses, that the token is only read.
- `PRIVACY.md`: a row for `api.github.com` — what is sent (the GitHub token), what comes back, how to turn it off
  (remove Copilot from Tracked AI services, or hide the widget).
- `CHANGELOG.md`: one line under the next version.

## Risks

- `copilot_internal/user` is undocumented. Treat every unexpected shape as `Unrecognized` and keep the last value.
- Running `gh` must stay `ArgumentList`-based, bounded and unlogged, like `CodexBar`/`CodexQuota`.
- A Copilot-CLI-only user keeps its token in the OS keyring, which is out of reach here. Say so in the hint
  rather than reading the keyring.
- No account was available while writing this plan, so the reply shape comes from CodexBar's `docs/copilot.md` and
  must be confirmed against a real reply before the upstream PR. The `gh` token on this machine has
  `gist, read:org, repo, workflow`; if the endpoint refuses it for scope reasons, add the fallback first.

## Issue draft (upstream, sent together with both PRs)

> **Quotas: Copilot premium requests and OpenCode Go's usage window**
>
> Follow-up to #459. You were right that OpenCode has no limit of its own — the exception you named (a paid plan)
> now has an endpoint, and Copilot has a limit PhoneBox does not read yet. Two providers, two pull requests, both
> read-only and off unless a page shows them.
>
> **Copilot** publishes the monthly premium requests with a reset date. It is readable with the token CodexBar
> documents in its `docs/copilot.md` — `~/.config/github-copilot/apps.json`, or `gh auth token` — against
> `GET https://api.github.com/copilot_internal/user`, which answers
> `quota_snapshots.premium_interactions { entitlement, remaining, percent_remaining, quota_reset_date }` (plus
> `chat`, `completions`). Used % = `100 - percent_remaining`, reset = `quota_reset_date`.
>
> **OpenCode** (paid Go plan) publishes its three meters since sst/opencode#16513 (2026-08-11):
> `GET https://opencode.ai/zen/go/v1/usage` with a Bearer workspace key, answering
> `usage.rolling|weekly|monthly = { status, percent, resetsAt }` — three windows with reset times, which is what the
> Quotas widget draws. Keys come from `OPENCODE_API_KEY`, `opencode.json`, or the CLI's `auth.json`.
>
> Proposal: two more ids in **Tracked AI services** (`copilot`, `opencode`), no new settings, polled only while an
> enabled page shows them (the Grok pattern), token never refreshed and never sent to the phone. Zen's prepaid
> balance stays out of scope: it is a balance, not a limit.

## PR description draft (upstream)

> **AI quotas: a Copilot provider (#<issue>)**
>
> Adds Copilot to `AI quotas`, the `CodexBar` widget, the Quota ring and the Clock status line, reading the monthly
> premium requests with their reset date from `api.github.com/copilot_internal/user`.
>
> - Token: `~/.config/github-copilot/apps.json` / `hosts.json`, else `gh auth token`. Read only, never refreshed,
>   never logged, never in the snapshot.
> - Polled only while an enabled page shows Copilot (`ShowProviderQuota("copilot")`); 180 s, `Retry-After`,
>   backoff, last good reading kept on 401 and on unknown replies.
> - `unlimited` and prepaid-style replies never become a percentage: they stay a note in `Extra`.
> - Tests: fixtures for paid, unlimited, `subscription_ended`, 401 and malformed replies; no test opens a socket.
> - Docs: GUIDE, a `PRIVACY.md` row for `api.github.com`, CHANGELOG.
>
> Verified: `tools/check-release.py`, `dotnet test`, `assembleDebug`, and the card on a phone showing a real
> account's premium requests next to Claude and Codex.
