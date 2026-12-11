# ExamTools/HamStudy API Reference

What the Phase 1 ingestion client (`VeOps.Core/ExamTools/`) relies on. Shapes were
verified against real responses on the dev site (`examtools.dev`) on 2026-07-19; runnable
requests live in `api-examples/` (Bruno collection). ExamTools has no published API docs — this
is all discovered behavior, so re-verify if something starts failing after an upstream deploy.

Hosts: `https://examtools.dev` (test) / `https://exam.tools` (legacy production). **Confirmed live
2026-07-28: `https://alpha.exam.tools` is the current real production host** (HRCC's real
credentials/session data live there, verified directly against the API) — this is what
`ExamTools:BaseUrl` should point at for a real team, not `exam.tools`.

## Authentication

`POST /api/ve/login` with form-urlencoded fields `username`, `password`, `remember=0`.

- Success sets a session cookie; every subsequent call just carries the cookie jar.
- **The endpoint returns HTTP 200 even for bad credentials.** Failure is an
  `{"error": "..."}` JSON body — check for the `error` key, not the status code.
- Convention carried over from the prior client library: send a `Hello-Richard` header on the
  login request identifying the automation and the account running it, as a courtesy to the
  ExamTools maintainer.
- Expired cookies surface as 401/403 on API calls; the client re-logs-in once and retries.

## Endpoints used by ingestion

| Endpoint | Returns |
|---|---|
| `GET /api/veUser/sessions?team={teamId}` | **Only ever returns `state: "pend"` sessions** — confirmed live 2026-07-28 against 40 real HRCC sessions spanning 2024-04-27 to 2026-12-16, every single one `"pend"`, none `"done"`, even years-old ones. See "Closed sessions are a separate feed" below. Fields used: `_id`, `date` (UTC ISO), `vec` (e.g. `"arrl"`), `state`, `applicantCount`, `sessionDef.summary`. `sessionVes` is always `[]` in this list view. |
| `GET /api/veUser/sessions/{startDate}/{endDate}?group=all&team={teamId}` | **The actual source of closed (`state: "done"`) sessions** — `startDate`/`endDate` are `yyyy-MM-dd`. `group=all` means "include every status" (confirmed via the browser UI's own status dropdown: Open/All/Current/Pending/In-progress/Closed — not "every team"), not a synonym for omitting `team`; omitting `team` instead returns every team the login belongs to mixed together (confirmed live: one HRCC-account query without `team=` returned a session with `teamId: "KM6Z-F"` mixed in). `ExamToolsClient.GetTeamClosedSessionsAsync` calls this with a trailing ~30-day window to match `CompletedSessionBackfillWindow`. |
| `GET /api/veUser/sessions/{id}` | Single-session detail; same shape but `sessionVes` populated (`perm: 10` = lead/co-lead) and `sessionDef` gains `city`/`state`/`zip`. **Not** used for VE roster — `sessionVes` entries have `ve` (an internal Mongo ObjectId) and `callsign` but no display name; see `export/full.json` below for the endpoint Phase 7 actually uses. Not currently called by ingestion for any other purpose either. |
| `GET /api/veUser/sessions/{id}/export/basic.json` | `{ session: {date, state}, applicants: [...] }` — the candidate registration feed. Applicant fields used: `id`, `firstname`/`middle`/`lastname`/`suffix`, `email`, `frn`, `has_felony`, `created`, `city`, `state` (#463 — "who's local," a `Candidate.City`/`State` column on the session roster). Also available, still unmapped: `pin`, `phone`, `callsign`, `licenseClass`, `addr`, `zip`, `finalized`. |
| `GET /api/veUser/sessions/{id}/applicant/{applicantId}` | Per-applicant detail: everything above plus `status`, `exams[]`, `hasSigned`, `sentEmails{}`. Used by `ExamResultSyncService` for `exams[]` — see "Applicant exam results" below. |
| `GET /api/veUser/sessions/{id}/export/full.json` | `{ DEVDOC: { ..., VEs: [{call, name, number?}], applicants: [...] } }` — used by Phase 7 (`VolunteerExaminerSyncService`) purely for `DEVDOC.VEs`, the only endpoint that pairs a VE's callsign with a real display name (`sessionVes` above has callsign only). `number` (when present) is a VEC-issued VE accreditation number, **not** an FCC FRN — deliberately not mapped onto `VolunteerExaminer.Frn`. The `applicants[]` in this payload are ignored (ingestion already gets candidates from `export/basic.json`); `DEVDOC.applicants[].signingVes` also carries per-candidate VE names, unused for now — Phase 7 only needs the session-level roster, not who-signed-whom. Wrapper key may differ on prod, per the note below. |
| `GET /api/veUser/sessions/{id}/vecDownload/ExamSession_{vecCode}_archive.zip` | **The VEC archive** — the file ARRL's upload page asks for (issue #197). `{vecCode}` is `Vec.MatchCode` lower-cased (`arrl`). Verified live 2026-08-18 against a closed MARC session: returns `application/octet-stream` with the real filename in **`Content-Disposition`** (the URL's own filename is generic and identical for every session); an incomplete session answers a genuine **403**. Full detail in `docs/arrl-vec-submission.md`. |

Every field of a session definition, what VeOps sends and where each value comes from: [`examtools-session-fields.md`](examtools-session-fields.md).

## Semantics worth knowing

- **No cancelled state exists.** A cancelled session simply disappears from the team feed; a
  reschedule shows up as a changed `date` on the same `_id`. Phase 1's detection logic is built
  on exactly this (see `SessionIngestionService`).
- **A signed-out request arrives as 200 with HTML, not as 401 (fixed 2026-08-18, issue #412).** The
  unauthenticated SPA shell and the `/portal/veLogin` redirect noted below are not just a curiosity for
  a browser fetch: `HttpClient` follows the redirect, so the app receives a web page with a success
  status. `ExamToolsClient.GetJsonAsync` used to re-authenticate on 401/403 only, so this sailed past
  the status check and died in `System.Text.Json` as `'<' is an invalid start of a value. Path: $ |
  LineNumber: 0`, naming neither the endpoint nor the cause. It now treats an HTML body exactly as it
  treats a 401 — one forced re-login and one retry — and if the second answer is still HTML it throws
  `ExamToolsResponseException`, which names the request and quotes the first 200 characters of the
  response. Once, never in a loop: a second HTML answer after re-authenticating is not a stale cookie.

- **Stale `"pend"` sessions exist.** The team feed can contain sessions years past their date
  still in state `"pend"` (observed live on the dev feed: sessions from 2023/2024). Ingestion
  refuses to first-ingest a `"pend"` session more than a day past its start so downstream phases
  never create Zoom/Discord events for dead sessions.
- **The closed-sessions `endDate` is EXCLUSIVE (found live 2026-08-10, fixed same day).** Measured
  against the real feed: `2026-04-01/2026-04-30` returned 25 sessions ending on the 29th, while
  `2026-04-01/2026-05-01` returned 27 — the two sessions held on the 30th — and still nothing from
  1 May, so it is a strict `<` rather than an off-by-one that happens to help.

  This cost **months of silent data loss**. `HistoricalImportService.Chunks` splits a range into
  calendar months and yields inclusive month-ends, which went straight to the endpoint, so **every
  chunk dropped its final day** — roughly twelve days a year, for every team and every range ever
  imported. Nothing failed anywhere: the request succeeded, the response was valid, and the sessions
  simply were not there afterwards. It surfaced only because a VE who worked on 31 May 2026 showed
  as inactive since the previous August, and HRCC's own bot — reading this same API directly —
  disagreed.

  **`ExamToolsClient.ClosedSessionsPath` now adds the day**, so `GetTeamClosedSessionsAsync` takes an
  **inclusive** range like every caller already assumed. The adjustment lives in the client rather
  than at the call sites: the contract had been documented as half-open and the one caller *still*
  got it wrong, invisibly, which is the argument for making the API mean what people read it to
  mean. `ExamToolsClosedSessionRangeTests` pins it, including month, year and leap boundaries.

  **Anything imported before 2026-08-10 is missing its month-end sessions** and needs re-importing to
  backfill — the import is idempotent, so re-running a range is safe.

- **Closed sessions are a separate feed, not a `state` value in the pend list (found live 2026-07-28,
  fixed same day).** Issue #22's original implementation checked `remote.State == "done"` on the
  result of `GetTeamSessionsAsync` — logically correct, but that endpoint **never** returns a
  `"done"` session in real data, so the check could never fire; a real HRCC session from the night
  before was still missing from the local DB after ingestion ran clean with zero errors. Found by
  querying the live API directly and diffing against the browser UI's own session list, which
  showed sessions the ingested feed didn't. Fixed by adding `GetTeamClosedSessionsAsync` (the
  date-range endpoint above) and merging its results into `SessionIngestionService`'s candidate set
  for new-session ingestion, deduped by `_id` against the pend feed.
- **Completed-session backfill (issue #22, 2026-07-28).** A `"done"` session was never first-ingested
  at all before this — teams wanted to start tracking past candidates/VE stats for sessions that
  already happened. `SessionIngestionService` now also first-ingests a `"done"` session (sourced from
  the closed-sessions feed above), but only within a trailing ~30-day window
  (`CompletedSessionBackfillWindow`) — same reasoning as the 1-day `"pend"` grace above: a `"done"`
  session from years ago is exactly as undesirable to backfill as a zombie `"pend"` one. The `"pend"`
  window itself is untouched. Because a newly-backfilled session's scheduled time is already in the past,
  `Session.HasEnded(now)` gates two downstream passes so they don't act on it as if it were live:
  `SessionEventSchedulingService` skips Zoom meeting/Discord event creation
  (`SchedulingResult.SessionsSkippedPastDue`), and `CandidateNotificationService`'s automatic
  `RegistrationConfirmation` scan skips sending a "you're registered!" email for something already
  over (the manual "resend confirmation" admin action is intentionally unaffected — a human
  explicitly clicking resend means it regardless of date). Payment-link generation and VE roster
  sync are deliberately left untouched — a late/retroactive payment and VE-stat tracking are exactly
  what this backfill is for.
- **FRN placeholder:** applicants who register without an FRN come through with an all-zeros
  `frn` (`"0000000000"`). Ingestion maps that to `Frn = null` + `FrnMissingAtRegistration = true`.
- `GET .../applicant` (collection, no id) is a 404 — there is no plain applicant-list endpoint;
  `export/basic.json` is the list. `applicantCount` on the session lets the poller skip the
  PII-bearing export call when nothing is registered.
- `export/full.json` returns a fuller session document (team, VEs, stats, applicants). **Live-verified
  2026-07-20** against a real examtools.dev session: on dev it's wrapped under a `DEVDOC` key,
  `DEVDOC.VEs` is `[{call, name, number?}]`, confirmed as the VE roster source for Phase 7 (see
  `docs/ve-tracking.md`). **Live-verified 2026-07-29 against real prod (`alpha.exam.tools`) data —
  the wrapper key genuinely differs on prod, more than expected: prod doesn't wrap the payload at
  all.** `VEs`/`applicants` sit at the top level instead of under `DEVDOC`, same field shape
  (`[{call, name}]`). This silently meant `VolunteerExaminerSyncService` found zero VEs for every
  real HRCC session (issue #38) — `ExamToolsFullExport.ResolveVes()` now checks both shapes.
- Other discovered-but-untested paths (from the site's JS bundles): `.../applicant/{id}/email`,
  `export/basic` (non-JSON), `form605.pdf`, `laurel_export.csv`, `w5yi_export.csv`.
  (`vecDownload/*.zip` was on this list until 2026-08-18; it is verified now — see the table above
  and `docs/arrl-vec-submission.md`.)

## Applicant exam results (2026-07-28)

`ExamResultSyncService` closes a gap found live tonight: a real HRCC candidate ("Terrance A Harris")
failed his General exam at a real session, but the app had no idea — `ApplicationStatus` was still
`Unmatched` and `Tested` was still `false`, because nothing had ever told the Session Manager to click
"Mark failed." ExamTools had the graded result the entire time, on an endpoint ingestion had never
called before. Verified live via `GET /api/veUser/sessions/{sessionId}/applicant/{applicantId}`:

```json
{
  "status": "closed",
  "exams": [
    {
      "element": 3,
      "graded": true,
      "total": 35,
      "passing": 26,
      "correct": 23,
      "answered": 35,
      "passed": false,
      "valid": true,
      "startedAt": "2026-07-29T01:59:50.578Z",
      "stoppedAt": "2026-07-29T02:13:28.271Z"
    }
  ]
}
```

`ExamToolsApplicantDetail`/`ExamToolsExamResult` only map `exams[].graded`/`exams[].passed` — the
richer per-exam stats (`total`/`correct`/etc.) and the full registration PII this endpoint also
returns aren't needed by anything today.

A candidate can have more than one entry in the same sitting (passes a lower element, then attempts
and fails a higher one). **The outcome is decided by what they PASSED, not by whether anything
failed.** *(Corrected 2026-08-09; this paragraph described the opposite rule until 2026-08-15, which
is worth noting because the wrong version reads perfectly plausibly.)* The old test —
any-graded-and-failed means Failed — is wrong for the ordinary case of reaching above your current
class and missing: pass Element 2, fail Element 3, and you walk out a newly licensed Technician, but
the app called you Failed, recorded no license class, and never looked at you again. Only a candidate
who passed **nothing** is Failed. See `ExamResultSyncService`'s own doc comment for the full
field-setting/audit behavior and how it interacts with `PaymentReminderService`'s Reason=Retest logic.

### How far back the endpoint serves results (verified 2026-08-15)

**At least to January 2022.** This was an open unknown when the historical import was taught to fetch
exam results — nothing documents a retention window, and it was entirely plausible that old sessions
would come back with empty `exams[]`, which would have looked identical to "not graded yet". Settled
by running a multi-year import against real data: the stats page rendered a continuous monthly series
from Jan 2022 to Aug 2026, totalling 2,518 licenses earned (1,415 Technician, 798 General, 305
Extra), with no gap at the old end.

So a historical import may be pointed at any range this deployment has sessions for, and the results
will come back. If a range ever *does* return nothing while a recent one works, that is a retention
boundary being discovered — not a bug — and it belongs in this section.

## Per-team host override (issue #18, 2026-07-28)

`ExamTools:BaseUrl` (`ExamToolsOptions.BaseUrl`) is the deployment-wide default host, but a `Team`
can now override it via a nullable `Team.ExamToolsBaseUrl` column — e.g. a "dev team" running
against `examtools.dev` for testing while real teams poll `alpha.exam.tools`, all from the same
deployment. Chosen over an alternative `Team.ExamToolsEnvironment` (Dev/Production) enum design
because a free-text override matches the existing pattern every other per-team credential already
uses (nullable `Team` column, direct DB edit, no admin UI dropdown to maintain) and needs no code
change/redeploy if a third ExamTools host ever shows up — an enum would need both.

- `ExamToolsCredentials.For(team, globalDefaultBaseUrl)` is the one place the
  override-falls-back-to-global logic lives; both `SessionIngestionService` and
  `VolunteerExaminerSyncService` build their credentials through it instead of reading
  `Team.ExamToolsBaseUrl` directly.
- `ExamToolsClient` caches one `HttpClient`/cookie-jar pair per team, keyed by `TeamId`. Because the
  base URL can now change per-team at runtime (an admin edits `Team.ExamToolsBaseUrl` after the
  singleton already built a session for that team), `GetOrCreateTeamSession` compares the cached
  session's `BaseUrl` against the credentials' current one on every call and transparently rebuilds
  (disposing the stale `HttpClient`) on a mismatch, rather than requiring a process restart to pick
  up the change.
- Editable on the admin Team Settings page (`Pages/Admin/TeamSettings.cshtml`) alongside the rest
  of the ExamTools credentials — blank clears the override back to the global default.

## Creating a session (captured 2026-11-19, examtools.dev sandbox only)

Captured for issue #580 (candidate booking) and #518 (recurring sessions). **Not used by this app
today** — it is read-only against ExamTools. Everything below was observed by saving the New Session
form on **examtools.dev** (the sandbox; never run write calls on exam.tools or alpha) while signed in
as the WX0MIK test team. The call authenticates with the same session cookie as every other `/api/veUser/*`
endpoint, so the stored `Team.ExamToolsUsername` login would be the actor (see the attribution
constraint in CLAUDE.md).

`POST /api/veUser/addEditSession` — one endpoint for add and edit; `_id: null` creates. Returns 200.

```json
{
  "_id": null,
  "team": "<team ObjectId>",          "teamLoc": "<saved-location ObjectId>",
  "vec": "arrl",                      "teamLeadCallsign": "WX0MIK",
  "summary": "Event name",            "duration": 3600,
  "online_session": true,             "schedule_only": false,
  "prereg_required": false,           "invite_only": false,   "no_pin": false,
  "max_participants": 0,              "elements": [],         "test_fee": 15,
  "time_zone": "America/Chicago",     "start_date": "2026-12-01T01:00:00.000Z",
  "city": "Mankato", "state": "MN", "zip": "56001-",
  "emailRegistrationName": "", "externalRegistrationLink": "", "formattedAddr": "", "address": "",
  "location": null, "geoPoint": null, "cveNotification": null, "contactEmail": null
}
```

- `duration` is **seconds**. `start_date` is a UTC instant; the form's date and time are in `time_zone`.
- **`online_session` is the remote / in-person flag** (#575). In-person fills `address`, `city`/`state`/`zip`,
  `geoPoint` and `teamLoc` — see the mapping from a saved location below (read from live data 2026-12-08).
- `teamLoc` is a saved location picked from the team's own list (an "Online" entry exists for remote).
  The team ObjectId and `teamLoc` come from `GET /api/teams/team`.
- The new session reads back from `GET /api/veUser/sessions/{from}/{to}?group=all` with `state: "pend"`.
- **Edit** is the same `POST /api/veUser/addEditSession` with `_id` set to the **session definition id**
  (`sessionDef._id`, not the per-date session `_id`). The form re-posts the whole stored definition
  (plus `created`, `modified`, `owner`/`ownerDoc`, `__v`) with the changed field, e.g. `duration: 5400`.
  Verified: the list showed 19:00-20:30 afterwards. A cheap way to build an edit is read-modify-write
  of the stored definition, not a hand-built body.
- **Delete** is `DELETE /api/veUser/addEditSession/{sessionDefId}` with no body; the UI asks "This
  cannot be undone" first. Verified on two sandbox sessions (WX0MIK).
- **In-person** (captured 2026-11-19): `online_session: false`, `teamLoc` = a saved non-Online location
  of the team, and the address fields filled from it: `address` ("100 East Main Street"), `formattedAddr`,
  `city`, `state`, `zip`, and `geoPoint` as GeoJSON `{"type":"Point","coordinates":[lng,lat]}`
  (longitude first). `location` stayed `null`. The form's location list is filtered by session type: an
  in-person session offers only physical locations, an online one only the "Online" entry. For the
  Online entry `zip` is `"56001-"` and `geoPoint` is `null`.
- **Rejection shape:** an invalid body (no team) returns **HTTP 403**
  `{"type":"ForbiddenError","message":"Invalid Team","data":"","code":403}`. A failure is therefore a
  non-200 status with a JSON body, unlike login, which answers 200 with an error body. Only this one
  error was probed; other validation failures were not.

### Linking to a session in ExamTools' own web app (2026-12-08)

A session's management page is `{host}/ve/sessions/{session _id}/` (for example `https://exam.tools/ve/sessions/<id>/`),
the page a Session Manager works a session from. `ExamToolsLinks.SessionUrl` builds it on the team's own host
(`Team.ExamToolsBaseUrl`, else the deployment default) so a team on examtools.dev links to examtools.dev, and returns
null for a host that is not http(s). The session page shows it as "ExamTools — Open session", in a new tab. The public
sign-up page for the same session is `{host}/{session _id}`; that is the page candidates see, not this one.

### Reading a definition, and the two text boxes (verified 2026-12-08, read-only, live MARC session)

- `GET /api/veUser/addEditSession/{sessionDef._id}` returns the session definition as the edit form loads it. The
  plain session detail (`GET /api/veUser/sessions/{id}`) does **not** carry the two text boxes; this does.
- **Publicly visible notes** is `notes`, **Notes for applicant (email)** is `emailText`. Both are Markdown strings
  (headings, an image, links), a few thousand characters. `description` is also present and was empty.
- The stored definition adds server bookkeeping that a create must not send: `created`, `modified`, `owner`,
  `ownerDoc`, `teamDoc`, `instanceDoc`, `id`, `__v`.
- **Saved location → session fields (read-only, 2026-12-08).** A location has `_id`, `type`, `team`, `addrName`, `city`,
  `state`, `zip`, `addr`, `location` (a GeoJSON point) and sometimes `gmapsAddrString`. An in-person session carries
  `address = addr`, `geoPoint = location`, `city`/`state`/`zip` copied, `teamLoc = _id`, `online_session = false`;
  `formattedAddr` was absent or empty on every real session read, so it is not sent. An online session may carry a bare
  or full `teamLoc` with no `address`/`geoPoint`. `DELETE /api/veUser/addEditSession/{defId}` returning 404 means the
  session is already gone; a 403 with an ExamTools message is a refusal.
- A team's saved locations: `GET /api/teams/{teamObjectId}/locations` — each has `type` (`bare` for a remote
  location named for a person's call sign or a place, `full` for a physical address), `addrName`, `city`, `state`,
  `zip`. The team's object id is `team` on each entry of `GET /api/teams/team`. A session created before saved
  locations existed can have `teamLoc: null` with `city`/`state`/`zip` set directly (the live MARC sessions do).
- `GET /api/veUser/sessions?team=` takes the **team code** (`teamDoc.teamId`, e.g. `MARC`), not the object id; with
  the object id it answers 200 and an empty list. With no `team` it returns every team the login belongs to.
