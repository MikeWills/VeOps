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
- One candidate at a time per window to start.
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
2. **Phase 2** — create the session in ExamTools on approval; also in-person sessions (#575) through a
   saved team location.
3. **Phase 3** — recurring sessions (was #518): a per-team rule such as "3rd Tuesday" generates dated
   sessions, one create per date, through Phase 2's create path. Not the same as Phase 1's optional
   "repeat this window for N weeks", which only copies availability rows. Open: where the rule
   lives, how far ahead to create, what happens to generated sessions when the rule changes.

## Data model and its migration (PR 1)

Four tables, all a team's own and all cascading with it (and named in `TeamDeletionService`, which
`TeamDeletionCoverageTests` enforces): `TeamBookingSettings` (one row per team, keyed by `TeamId`),
`TeamBookingDurations` (unique on team + level), `AvailabilityWindows` (not unique — several per
date), `BookingRequests` (not unique on team + start, because lengths vary). `ExamLevels` is a flags
enum, deliberately not `LicenseClass`, which is a candidate's *result*.

- **Availability is wall-clock in the team's zone.** `AvailabilityWindow` stores a local date and
  times; `TeamBookingSettings.TimeZoneId` (default `America/New_York`) says which zone. A booking
  converts to UTC when it is frozen onto a request. Not in the original agreed design, which said
  only "date, start time, end time" — a window needs a zone to mean anything.
- **Defaults** (`BookingDefaults`): lead time 60 min, increment 30 min, 30 days ahead, lengths
  30 / 30 / 45. The 60 / 30 / 30 are placeholders to be edited per team on the settings screen.

**Migration `BookingDataModel` — rollback path.** Purely additive: it creates the four tables and
their indexes and touches nothing that exists. Code rollback needs nothing; the new tables are simply
unused. To undo the schema as well, restore the pre-deploy snapshot (key ring first, then database), or
on a database nobody has booked against, `dotnet ef migrations remove` before it ships /
`DROP TABLE` the four tables. Nothing writes to them until PR 3 (the public page).

**Open before PR 3 ships: retention of `BookingRequests` PII** (name, email, call sign — people who
may never become candidates). The PII purge job must cover it, and the rule for a request that was
declined, expired or never approved needs deciding. Tracked on #580.
