# Candidate self-booking (#580)

A candidate books an exam time from a team's published availability; a team lead or Session
Manager approves it; approval produces the session and the usual Zoom/Discord/Square/email
pipeline. Recurring sessions (#518) are Phase 3 of the same work. The issue
([#580](https://github.com/MikeWills/VeOps/issues/580)) is the single list of outstanding work; this
file is the rationale that has to outlive it.

## Decisions (2026-12-07)

- **Approval lives on the Sessions page, under the sessions list** — not Applicant Status, not a new
  screen. A pending request is a thing waiting to *become* a session, so it sits beside sessions.
- **A banner on every page whenever anything is pending**, for a user who can approve it. Scoped like
  everything else: only requests for the teams that user may manage (`SessionAccessScope`), so a
  user with nothing to act on never sees it. The banner links to the list on the Sessions page.
- **All three roles may approve:** TeamAdmin, TeamLead and SessionManager (SystemAdmin as always).

## Agreed design (2026-11-16)

**Availability is per date, not weekly.** `AvailabilityWindow`: team, date, start, end; several
windows per day; a date with no rows is closed. Slots are derived at render time (window cut at the
team's increment, lead time applied), never stored.

**Team booking settings:** lead time in minutes (15-minute "test right now" teams up to 24 h+), slot
increment, max days ahead.

**Duration per level, per team.** `TeamBookingDuration`: team, level, minutes; defaults 30 / 30 /
45. A candidate books 1 to 3 levels and the length is the **sum** (30, 60, 105 by default). Start
and end are **frozen on the booking** so later duration edits do not move existing bookings. The
picker offers only starts where the whole summed block fits inside one open window.

**BookingRequest:** team, candidate name/call sign/email, levels, start/end (UTC), status
(Pending/Approved/Declined/Expired), decided by.

**Rules, all server-side**
- Lead time is checked at submit **and again at approval**.
- Double-booking is an overlap check (`newStart < existingEnd AND newEnd > existingStart`) in a
  transaction at approval. A unique index on (team, start) is **not** enough with variable lengths.
  Test it on real SQLite, not InMemory.
- One candidate at a time **per lead**, to start. Windows belong to a lead (below), so two leads whose
  windows overlap in time can each take a candidate at once; the overlap check is per lead, not per team.
- Pending requests past their start time expire via a scan-based job.
- The public page is anonymous, rate-limited and antiforgery-protected (same shape as the youth-rate
  page).
- Notifications (new request to lead/SM, approve/decline to the candidate) go through the existing
  message trigger system.

## ExamTools write path

ExamTools exposes create, edit and delete (`docs/examtools-api.md`, "Creating a session"). Two things
that change how this is built:

- **Creation must be retry-safe**: query-before-create by team + start, per the established
  pattern. A crash between ExamTools accepting the create and this app saving would otherwise leave
  a duplicate.
- **Every create/edit is attributed to the stored credential's account** in ExamTools' audit log,
  never to the lead who clicked. This app's own audit log must record who approved.

## Phasing

1. **Phase 1** — availability, booking settings and durations, public booking page, approval list on
   the Sessions page, the every-page banner, emails. No ExamTools write.
2. **Phase 2** — create the session in ExamTools on approval (built, see "Creating the session" below);
   also in-person sessions (#575) through a saved team location, the lead's call sign, and removing the session
   when a booking is cancelled (all built — see "Follow-ups to Phase 2" below).
3. **Phase 3** — recurring sessions (was #518): a per-team rule such as "3rd Tuesday" generates dated
   sessions, one create per date, through Phase 2's create path. Not the same as Phase 1's optional
   "repeat this window for N weeks", which only copies availability rows. Open: where the rule
   lives, how far ahead to create, what happens to generated sessions when the rule changes. **Built** — see
   "Recurring sessions (Phase 3)" below for the answers.

## Data model and its migration (PR 1)

Five tables (four a team's own, plus `BookingRequestSlots` under a request), all cascading with their owner (and named in `TeamDeletionService`, which
`TeamDeletionCoverageTests` enforces): `TeamBookingSettings` (one row per team, keyed by `TeamId`),
`TeamBookingDurations` (unique on team + level), `AvailabilityWindows` (not unique — several per
date), `BookingRequests` (candidate, levels, status) with up to three `BookingRequestSlots` (start/end frozen per offered time; **at most one Approved slot per request, enforced by a filtered unique index**; not unique on start, because lengths vary). `ExamLevels` is a flags
enum, deliberately not `LicenseClass`, which is a candidate's *result*.

- **Availability is wall-clock in the team's zone.** `AvailabilityWindow` stores a local date and
  times; `TeamBookingSettings.TimeZoneId` (default `America/New_York`) says which zone. A booking
  converts to UTC when it is frozen onto a request. Not in the original agreed design, which said
  only "date, start time, end time" — a window needs a zone to mean anything.
- **Defaults** (`BookingDefaults`): lead time 60 min, increment 30 min, 30 days ahead, lengths
  30 / 30 / 45. The 60 / 30 / 30 are placeholders to be edited per team on the settings screen.

**Migration `BookingDataModel` — rollback path.** Purely additive: it creates the five tables and
their indexes and touches nothing that exists. Code rollback needs nothing; the new tables are simply
unused. To undo the schema as well, restore the pre-deploy snapshot (key ring first, then database), or
on a database nobody has booked against, `dotnet ef migrations remove` before it ships /
`DROP TABLE` the five tables. Nothing writes to them until PR 3 (the public page).

**Retention (decided 2026-12-07).** Booking data is kept exactly as long as candidate PII: the
deployment-wide `SystemSettings.PiiRetentionWindowDays`, and like `PiiPurgeService` it does nothing
while that is unset. Past rows are **deleted**, not blanked, once they are at least that many whole
days old: a `BookingRequest` by the end of its slot (`EndUtc`), whatever its status, and an
`AvailabilityWindow` by its `Date` (no PII, but nothing past is kept longer than the PII is). An
approved request has already produced a session and candidate, which carry their own retention, so
the request row is not needed after. **Built — it is in `PiiPurgeService`**, which landed before the public page shipped,
since the public page is the first thing that writes PII here.

## Who edits what (decided 2026-12-07)

- **Every window belongs to a lead** (`AvailabilityWindow.LeadUserId`): "Lead 1 tests 11–1, Lead 2
  tests 4–6 the same day." **Anyone who can work the team may add or edit any lead's windows**, to
  keep it simple (the audit log records who changed what); the lead is whose session it is, not who
  may edit it.
- **A candidate sees one time, not a lead (decided 2026-12-07).** Where two leads' windows cover the
  same time the picker shows a single slot, and the leads sort out between themselves who runs it
  ("one will take over and the other will help out"). So the booking request carries **no lead at
  submit**; a time is full when approved bookings covering it equal the number of leads whose windows
  cover it, and the lead is recorded at approval. (My reading of the decision — the per-lead overlap
  check above becomes this count.)
- **`teamLeadCallsign` in Phase 2 is the Session Manager the lead operates under (decided
  2026-12-07)**, not the lead's own call sign: for a SessionManager or TeamAdmin window owner it is
  their own `User.CallSign`; for a TeamLead it is their manager's (`User.ManagedByUser.CallSign`).
  `User.CallSign` is optional (a Session Manager need not be licensed for the app to work), so it can
  be missing; Phase 2 must refuse to create a session without one and say whose call sign to add.
  The availability page should warn when a window's resolved call sign is missing, rather than
  discover it at approval.
  Deleting a lead's account removes their windows (their own availability, like a team membership);
  deleting someone who *decided* a booking request is refused, like every other history reference.

- **The availability schedule is open to every role that can work a team's sessions** (SystemAdmin,
  TeamAdmin, TeamLead, SessionManager), scoped to the teams they may manage. It is therefore **its own
  page, not a Team Settings section**, because Team Settings is admin-only and anyone who runs
  sessions should be able to say when they are free.
- Booking settings (lead time, increment, max days, time zone) and the per-level durations are team
  policy rather than a schedule, so they stay on Team Settings for admins. Not stated by Mike; easy
  to open up if wanted.

## The availability page (PR 2)

`Pages/SessionManager/Availability`, `[Authorize(Roles = RoleGroups.AllRoles)]`, with a nav link for
every role. The rules live in `AvailabilityService` (Core), not the page:

- Add and delete only; to change hours, remove and re-add. Edit can come if it is missed.
- A window needs end after start, a date no earlier than **today in the team's zone**, a lead who is
  on the team (SystemAdmins are not on a roster), and no overlap with **that lead's own** other
  window that day. Back-to-back is fine; two different leads overlapping is the normal case.
- Everything is checked against the window's own team, never a team id the browser sent. Anyone who
  can view the team may add or delete.
- Add and delete are audit-logged with the team id, so a TeamAdmin sees them.
- A window whose lead resolves to no ExamTools call sign (`ExamToolsLeadCallsign`) is flagged in the
  list, so the gap is visible long before Phase 2 needs it.

Booking settings and per-level durations are **not** here: they are admin-only team policy and go on
Team Settings (next).

## Notifications and multi-slot requests (decided / proposed 2026-12-07)

**Who is emailed when a request arrives (decided).** The **lead whose window covers the requested
time and the Session Manager that lead operates under**, by default. Where the time is **shared**
(several leads' windows cover it) it goes to **all of those leads** (and their managers), de-duplicated
so nobody gets two. **The banner on every page covers everyone else** who can approve. One email per
*request*, however many times it lists. Through the message trigger system, like the rest.

**A candidate may ask for up to three different times (decided — requirement; the model below is a
proposal).** They are alternatives for the *same* exam, so approving one means the others are no longer
wanted. **Sending a "declined" email for the other two would be confusing**, because the candidate has
just been approved. So:

- **No per-time declines, ever.** A candidate receives at most one outcome email per request: *approved
  for <time>*, or *declined* (only when nothing was approved).
- **Proposed model:** one `BookingRequest` (candidate, levels, status) with up to three
  `BookingRequestSlot` rows (start, end — each frozen at request time, each with its own length from the
  levels). Approving picks **one slot**; the request becomes Approved, records which slot, and the others
  are closed silently as *Superseded* — a state, not an email. **Decline** applies to the whole request
  and is the only decline email.
- **A slot can die on its own** (another candidate is approved into it, its window is removed, its start
  passes). The request stays pending on its remaining slots; the approval screen shows which are still
  open and offers only those. If none are left the request expires — one *expired* outcome, not three.
- **The approval screen** therefore lists a request with its slots and offers "Approve this time" per
  open slot plus "Decline request".
- Because the data model is not merged yet, splitting slots out of `BookingRequest` is a small change to
  PR 1 now and a migration later.

**Open:** whether a candidate is emailed on *submit* ("we got your request"). Recommended, not decided:
without it, a mistyped address is never discovered.

## The public booking page (PR 3)

`/Book/{teamCode}` (the team's ExamTools code, already public) is anonymous, antiforgery-protected and in the
Interactive rate-limit bucket. A team takes bookings when it has upcoming availability windows — there is no
separate on/off switch, and a team with no settings row uses `BookingDefaults`.

- **Slots** come from `SlotCalculator` (pure). A block must fit inside one lead's window; starts step from each
  window's start; lead time bounds the earliest start (inclusive), max-days the latest. Window times are
  wall-clock in the team zone, so DST moves the UTC hour; a time in the spring-forward gap is skipped.
- **Capacity**: a time is full when approved bookings overlapping it equal the leads covering it. Pending requests
  hold nothing, so nobody can lock a calendar by filing requests they never keep.
- **Submit** (`BookingRequestService`) trusts nothing posted: every start is recomputed against the current slots,
  one bad time refuses the whole request, 1–3 distinct times, and one address may hold at most 3 pending requests
  per team. Each slot's end is frozen from the durations at submit time. The audit entry carries no name or address.
- **Retention**: `PiiPurgeService` deletes a booking request once its *last* slot ended more than
  `PiiRetentionWindowDays` ago, and availability windows once their date is that old. No-op while the window is
  unset. The privacy page says so.
- Not here yet: approval screen, banner, emails, expiry job (PR 4) and the ExamTools write (Phase 2).

## Decisions confirmed (2026-12-07)

- **Multi-slot requests are the model**: up to three offered times, one approved. Approving one supersedes the
  rest silently; a decline email goes out only when nothing was approved.
- **Candidate receipt email**: every submitted request sends a "We got your request" email to the candidate,
  immediately, listing the times they offered. It is separate from the approved/declined emails and goes out once
  per request, not per slot. Built in PR 4 with the other booking emails, as a message trigger.

## Approvals, the banner and expiry (PR 4a)

- **Approve one time** (`BookingDecisionService`): the chosen slot becomes Approved, the request Approved, every
  other slot **Superseded without a word to the candidate**. **Decline** is whole-request and closes every open
  slot. Anyone who can work the team may decide, like the availability schedule.
- **The time is re-checked at approval**, in one transaction, by asking `BookingSlotService` whether that start is
  still bookable *for the length frozen on the request*: window still there, lead time not run out, capacity not
  used up (approved bookings overlapping it < leads covering it). Otherwise `SlotUnavailable`; nothing changes.
- **Where it shows** (`BookingPendingQuery`): an approval list under the sessions list, and a banner on every page
  while anything is pending for the viewer's teams. Both come from one query, so the banner's count matches the
  rows. Requests whose times have all passed are hidden before the job marks them.
- **Expiry** (`BookingExpiryJob`, hourly, per team): Pending requests whose every slot has started become Expired.
  Nobody decides an expiry, so `DecidedByUserId` stays null.
- **Emails are PR 4b**, below.

## The booking emails (PR 4b)

`BookingNotificationService`, a team-wide step at the end of `TeamPipeline` (so it runs on the ~5-minute ingestion
tick, not a new job; a session-scoped refresh skips it). Three marker columns on `BookingRequest` —
`ReceiptSentUtc`, `StaffNoticeSentUtc`, `DecisionEmailSentUtc` — are each the filter and the idempotency guard, saved
right after their own send; a failed send leaves its marker null and is retried next tick.

| Email | To | When |
|---|---|---|
| **We got your request** | the candidate | request is Pending and no receipt yet |
| **New exam booking request** | each lead whose window covers an offered time, plus the Session Manager each operates under (`ManagedByUser`), one per distinct address | request is Pending |
| **Your exam time is approved** | the candidate | Approved; names only the approved time |
| **We are unable to schedule…** | the candidate | Declined (whole request) |

- **Never "declined" after "approved":** approval closes the other times silently, so nothing is sent for them.
- **Decided before its receipt went out** → the candidate gets the decision only; the markers are stamped without
  sending. **Expired sends nothing** (nothing was decided and every time had passed).
- **Staff recipients must be current:** a lead (and the lead's Session Manager) is emailed only while a member of
  this team and not deactivated (`LockoutEnd == MaxValue`). A lead who left still has windows; a manager may belong
  to other teams only.
- **Nobody valid covers any time** (a window was removed, or every covering lead left or is deactivated) → the team's
  TeamAdmins and Session Managers are told instead.
- **No submitter-typed text goes to the candidate's address.** The form is anonymous, so the address is unverified;
  the receipt, approved and declined emails say "Hello," and carry only the validated times. The name appears only
  in the staff notice.
- **No backfill:** only requests from the last 7 days are considered, so configuring email later never mails last
  month's requests. Unconfigured or muted email skips quietly and stamps nothing.
- Candidate-facing mail carries the team's monitoring Bcc; the internal notice does not (same rule as every other
  internal message).
- **Fixed text, not team-editable.** The message-rule engine's subjects are candidates and payments with fixed
  recipient roles; the staff notice goes to whichever leads cover the time. Editable templates would need a new
  trigger subject type — build it if a team asks.
- The decision email goes out on the next tick after approving (up to ~5 minutes), not instantly.

**Migration `BookingEmailMarkers`** adds three nullable columns to `BookingRequests` and nothing else. Rollback is the
pre-deploy snapshot (key ring first, then database); code rollback alone leaves harmless unused columns.

## The settings screen (PR 5)

**Team Settings → Candidate booking** (TeamAdmin and up, same authorization as the rest of that page): lead time
(0 minutes to 7 days), start times every 5–120 minutes in multiples of 5, days ahead (1–180), the availability time
zone, and each level's length (5–240 minutes). Validated in `TeamSettingsService.UpdateBookingSettingsAsync`, not on
the page, because these values drive an anonymous public page: a zero step would loop, an unknown zone would throw on
every load, an enormous lead time would silently close booking. It also shows the team's public address,
`/Book/<ExamTools team code>`.

- A team that never saves anything reads back the defaults; no row is needed and none is created by viewing.
- A level's length is stored only when it differs from the default, and the row is removed when set back, so a team
  that never customised a length keeps following the defaults.
- **Booking is open when the team has upcoming availability windows**, not when a settings row exists — saving
  settings does not open or close booking.
- The candidate emails always render times as Eastern/Pacific (`SessionTimeFormatter`), whatever zone the team's
  windows use; the zone setting affects only how availability windows and the public page's times are read and shown.

## Trying it locally on a throwaway database

`pwsh scripts/Start-TestSite.ps1` runs the Web app (`http://localhost:5158`) and the Worker on a separate SQLite
file and key ring — `vesessionmanager.test.db` and `.dataprotection-keys.test/`, the same paths
`appsettings.Test.json` names, both git-ignored — and never opens the normal dev database, which holds real team
data. `-Reset` deletes just those two and reseeds; `-WebOnly` skips the Worker (which is what sends booking emails
and expires old requests).

It runs in the Development environment because only that one seeds: a fresh database gets the fake team **WX0MIK**
(team code `WX0MIK`, so the public page is `/Book/WX0MIK`) and the four `*@example.com` role accounts. No team has any
integration credentials, so nothing external is called and no email leaves the machine. To see the emails, give
WX0MIK SMTP settings pointing at a local catcher and turn on Test Mode with an override address
(`docs/test-mode.md`) — otherwise they skip quietly and are retried once SMTP exists, for requests under 7 days old.

Both the script and the normal dev server want port 5158, so only one runs at a time. A hosted Test environment is a
separate decision: `appsettings.Test.json` is local-only by design (its comments say why), and a deployed box would
need its own hostname added to `AllowedHosts` and `App:PublicBaseUrl`.

## Creating the session (Phase 2)

An approved slot gets its ExamTools session from `BookedSessionCreationService`, the first step of the team
pipeline (team-wide only), so a session approved at 2:00 is created by the next ingestion pass and ingested in
that same pass — minutes, not an hour.

- **The new session is a copy of the team's newest session.** Its definition is read
  (`GET /api/veUser/addEditSession/{sessionDef._id}`) and posted back as a create (`_id: null`) with the booking's
  `start_date` and `duration` (seconds) and the team's two standard texts. Title, VEC, fee, seat limit, contact
  address, lead call sign and location all come from the copied session, so none of them is a setting here to get
  wrong. A team with no session yet has nothing to copy: the slot waits and a warning is logged.
  **Consequence worth knowing:** if the newest session is an ARRL one, the new session is ARRL at ARRL's fee. When a
  team switches VEC, create one session in ExamTools by hand; every booking after that follows it.
- **Only the fields ExamTools' own form posts are sent** (a whitelist in the service). Everything else on a stored
  definition — `created`, `owner`, `ownerDoc`, `teamDoc`, `instanceDoc`, `__v` — is server bookkeeping.
- **The two standard texts** (Team Settings, "Session text"): ExamTools' *Publicly visible notes* is `notes` and
  *Notes for applicant (email)* is `emailText`, both Markdown, the same on every session, so held once per team.
  Set, they replace the copied session's text; unset, the copied text is kept. Never applied to a session that
  already exists. The `description` field exists and is empty; it is unused.
- **Retry-safe without an id.** ExamTools returns none for what it made. Each approved slot has
  `ExamToolsSessionCreatedUtc`, the "needs a session" filter and the guard, saved right after each create. A crash
  between "ExamTools accepted it" and "recorded" is healed by looking the start up in the team's session list
  first and adopting what is there. Adoption is counted, so two bookings at one start (two leads) still get two
  sessions. A refusal leaves the marker null and the next pass retries.
- **Follow-ups, built:** the lead's call sign, in-person sessions and removal on cancel — see "Follow-ups to Phase 2"
  below. Still not done: *editing* a session whose booking changed (a booking cannot be moved, only cancelled and
  requested again). (Phase 3 recurrence is built — next section.)
- **Testing:** point a team at examtools.dev (Team Settings, ExamTools host) so creates land on the sandbox, never on
  exam.tools or alpha, where the data is shared and real.

## Follow-ups to Phase 2 (call sign, cancelling, in-person)

Three things the first version of Phase 2 left out, built together because each one touches the create path.

### The lead and their call sign

- **Who runs a booked time is decided at approval**, by `BookingLeadAssigner`, and recorded on the slot
  (`LeadUserId`). Only windows that hold the whole block *and* are for the same place (online, or the same saved
  location) count. Of those, a lead already running an overlapping approved booking is skipped; the person who
  approved it takes it when they are free ("approving is the natural way to say *I will*"), otherwise the
  lowest-numbered free lead — arbitrary but steady. With nobody free the lowest covering lead is named rather than
  none. An approval from before leads were recorded resolves the same way the first time the session is created.
- **`teamLeadCallsign` is that lead's Session Manager's call sign** (`ExamToolsLeadCallsign`, the 2026-12-07 decision):
  their own for a SessionManager or TeamAdmin, their manager's for a TeamLead.
- **Creation refuses when there is none**, rather than send ExamTools a session under someone else's name. The slot
  stays approved and pending, nothing is sent, the pass counts it (`Refused`), and the slot's `SessionNote` says in
  plain words whose call sign to add (or that a team lead has no Session Manager, or that no hours cover the time any
  more). Adding the call sign is the whole fix: the next pass creates it and clears the note. The note shows on the
  Sessions page under **Approved bookings**. The Availability page already warns up front when a window's lead has no
  resolvable call sign.
- **Recurring sessions have no lead**, so they keep the call sign of the session they copy, as before.

### Cancelling a booking

- **Cancel booking** (Sessions page, **Approved bookings**) sets the request to `Cancelled` and its slot to
  `BookingSlotStatus.Cancelled`, which frees the time at once (only Approved slots hold time) and writes
  `BookingRequestCancelled` to the audit log with who did it. The candidate is **not** emailed — the button says so,
  and whoever cancels tells them. Only an approved booking can be cancelled; a pending one is declined.
- **The ExamTools session is removed by the pipeline, not by the button** (`BookedSessionRemovalService`, step
  `BookedSessionRemoval`, after creation), so a cancel is instant and an ExamTools outage cannot hold it up. It is
  `DELETE /api/veUser/addEditSession/{sessionDef._id}`, the call ExamTools' own UI makes, verified on the sandbox.
  Deleting in a system shared with real candidates is the one irreversible thing here, so every rule is "when in doubt,
  leave it", and each decision to leave one is written to the slot's `SessionNote` (and the audit log) so a person can
  finish by hand:
  - only a session **this app created** — one it merely adopted (`ExamToolsSessionAdopted`) is never deleted, because it
    cannot prove it made it;
  - **never** when a candidate has registered, **or when the feed gives no applicant count** (only an explicit `0` counts as
    none), and never once the start has passed;
  - never one another approved booking or a recurring-session date still needs, and **only when exactly one session is at
    that start**. ExamTools returns no id for what this app creates, so with several sessions at one minute there is no
    proof which is ours, and "delete the spare" could remove one a person made by hand; those are left, with a note;
  - slots that already had a session when `ExamToolsSessionAdopted` was added were backfilled as adopted: their origin is
    unknown, and unknown means never delete;
  - a session already gone is simply recorded as done.
  It is retry-safe the same way creation is: `ExamToolsSessionClosedOutUtc` is both the "needs a decision" filter and the
  guard, saved after each one; a crash between ExamTools accepting the delete and the marker only costs a second look,
  which finds the session gone. A failure never escapes and is retried next pass.

### In-person sessions (#575)

- **Saved locations** (`TeamLocation`, Team Settings → *In-person locations*) are **picked from ExamTools' own list for
  the team** (`GET /api/teams/{teamObjectId}/locations`, read-only, only when you click *Find locations in ExamTools*) and
  stored as a snapshot — never typed in, because every in-person session needs ExamTools' own location id. Only physical
  (`full`) locations are offered; the `bare` entries are the online placeholder, which is what "no location" already means.
  A location a window or booking still uses cannot be removed.
- **A location is chosen per availability window** (default online). Online and in-person times at one start are two
  different choices for the candidate, and a booking only fills its own place's capacity (`SlotCalculator`).
- **A booking freezes its place** (`BookingRequestSlot.TeamLocationId`) when requested, like its end time; the server
  recomputes every offered time and place and never trusts the browser's. The public page and every email say plainly
  "online" or "in person: name — address".
- **The create path**: an in-person slot overwrites the place fields on the copied session — `online_session: false`,
  `teamLoc`, `address`, `city`/`state`/`zip`, `geoPoint` — and blanks `formattedAddr` (empty on every real in-person
  session read). The mapping was read from live data on 2026-12-08 and is in `docs/examtools-api.md`. An **online** slot
  never copies an in-person session: it reads back through recent definitions for the newest online one, and is refused
  (with a note) if the team has none, rather than being created in person.
- **Staff notices** (new request) go to the leads whose hours at *that place* cover the time, not any lead whose hours
  overlap.

**Not verified against ExamTools, stated plainly:** creating and deleting were written and tested against fakes. The
delete call and the field mapping were checked against what ExamTools returns for existing data, but a create *with a
location* has not been run against examtools.dev yet — that is for manual testing there, never exam.tools or alpha.

## Recurring sessions (Phase 3)

A team keeps up to ten **schedules** on Team Settings → *Recurring sessions*: "3rd Tuesday at 6:30 PM, 90 minutes,
make them 60 days ahead", on or off. The Worker's pipeline (`TeamPipeline`, step `RecurringSessionCreation`, right
after `BookedSessionCreation`, team-wide only) creates each coming date in ExamTools through the **same path an
approved booking uses** — `ExamToolsSessionTemplate` (copy the newest session, send only the form's own fields, the
team's two standard texts win over the copied ones) — so the two cannot drift on which fields they send. Answers to
the questions Phase 3 was left with:

- **Where the rule lives:** `RecurringSessionRules` (team, ordinal 1st–4th or last, weekday, start minute of day,
  length, look-ahead days, enabled). Wall-clock in `TeamBookingSettings.TimeZoneId`, like an availability window,
  so 6:30 PM stays 6:30 PM across a daylight-saving change (`RecurrenceCalculator`, pinned by test, including the
  non-existent 2:30 AM on spring-forward morning, which moves to the next hour instead of throwing).
- **How far ahead:** per rule, 7–180 days, default 60. Only future starts inside that window are made, never the
  past, so a new rule does not backfill and never fills a year of ExamTools at once.
- **Retry safety:** ExamTools returns no id for a session it made, so `RecurringSessionOccurrences` (unique on rule +
  start, saved right after each create) records every date dealt with, and the team's session list is read first so
  a crash between "ExamTools accepted it" and "recorded" adopts what is there instead of creating it twice.
  A refusal records nothing, stops the pass, and the next pass retries.
- **One session per start, however many rules name it.** A start already in ExamTools — by hand, from an approved
  booking, or made earlier in the same pass for another rule — is adopted. Different from Phase 2 on purpose: two
  candidates can share a time with two leads; two *schedules* on one start is a duplicated schedule.
- **What happens when a rule changes:** nothing happens to sessions already made. A rule is a recipe, not an owner:
  they have registrants on them, and this app has no ExamTools delete or edit. Editing the *time* of a rule makes
  the new start for the coming dates and leaves the old one where it is (remove it in ExamTools); disabling stops
  further creation; removing a rule forgets its recorded dates, so a rule recreated later would re-adopt any
  session still in ExamTools at those starts. A date recorded as done is never made again, so **a session deleted
  in ExamTools on purpose stays deleted**.
- **Audit:** `TeamRecurringRuleSaved` / `TeamRecurringRuleDeleted` (who changed a schedule) and
  `RecurringSessionCreated` (the app, no user, one per date created or adopted).

**Limits, stated so nobody finds them by surprise:** like Phase 2, the new session is a copy of the team's *newest*
session, so the lead call sign, title, VEC and fee are that session's (a team whose newest session is ARRL gets ARRL
sessions at ARRL's fee) and a team with no session at all has nothing to copy, so creates nothing until one exists.
Online sessions only (in-person via a saved location, #575, is still not built). A booking approved at a schedule's
start shares the schedule's session rather than getting a second one (Phase 2 adopts what is there).

## Where sessions are made from (2026-12-08)

Mike, after the booking stack shipped: *"I have to go all over the place to find this stuff."* The
Sessions page now has two buttons, **Add open times** (the Availability page) and **Create sessions**
(`SessionManager/CreateSessions`). The second holds a one-session form and the team's recurring
schedules, the same list Team Settings shows, so either place edits the same rows.

**Open to every role, TeamLeads included** (*"Anyone can create these"*), scoped to the teams the user
works (`SessionAccessScope.CanView`) like Availability. This widens who can write to the shared
ExamTools: before, only admins could add a recurring schedule. A one-off session is made by
`SingleSessionCreationService` through the same copy-the-newest-**online**-session template as the other
two paths. It refuses a start already in ExamTools (double-click, or two people asking for the same
time), a past time, a time inside a clock change's skipped hour, and a length outside 5 to 480 minutes.
Each one is audited as `SessionCreatedByHand`. A failed create is reported and the person tries again;
the already-there check stops a duplicate.

### Choosing the VEC

Mike: *"how do I pick which VEC I'm using? I'd like to default it. When creating a new session on ET."*
`Team.DefaultSessionVecCode` (Team Settings, "Default VEC") holds an ExamTools `vec` code, validated
against the VECs table. Every creation path (booked, recurring, one-off) then copies the newest session
**for that VEC** rather than the newest session, so the fee, seats and texts that go with a VEC come
along instead of being mixed with another's. The one-off form on Create sessions has its own VEC picker,
preselected to the team default, which wins for that session.

**What it costs:** a team that has never run a session for a VEC has nothing of that VEC's to copy, so
nothing is created for it (a note on a booking, a "failed" count on a recurring pass, a message on the
form) until someone makes one in ExamTools by hand. Reads back at most 8 recent definitions. Left unset,
behavior is unchanged.

**Rollback:** migration `TeamDefaultSessionVec` only adds a nullable column to `Teams`. A code rollback
leaves it harmlessly in place; the pre-deploy snapshot is the data path back.

## Where the lead call sign comes from (2026-12-10)

`ExamToolsLeadCallsign` reads the lead's **linked VE record** first and falls back to the call sign typed on
the login (a TeamLead uses their manager's). Mike: it "should just pull from their VE record... otherwise
it's duplicate information." Admin → Users no longer has a "Set call sign" editor; an admin links a login
with **Link to VE record…** (a picker scoped to their teams, so it works for a login with no call sign —
the old suggestion needed one). The create-user form still takes a call sign, as the fallback for a login
with no VE record. A window shows "No call sign for ExamTools" until the login is linked or has one.
