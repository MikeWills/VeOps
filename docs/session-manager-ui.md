# Session Manager Candidate Actions (Phase 9b)

The Claude Design mockup handoff (`design_handoff_veops_admin_ui/`, delivered as a zip
and extracted into the repo — the design pass the spec's Phase 9 checkpoint calls for) drove the
UI; recreated pixel-close in Razor Pages (`Pages/SessionManager/`) with a self-contained
`wwwroot/css/app.css` design-system stylesheet (dark chassis, IBM Plex Sans/Mono — Inter/JetBrains Mono since 2026-09-11, see
`docs/typography.md` — chip/kebab/
modal components, light+dark via `data-theme`) and a small vanilla-JS file (`wwwroot/js/app.js`, no
framework — theme toggle + kebab-menu open/close + modal open/close), not the mockup's static
per-file `<script>` blocks.

> VE-facing screens have since grown well past this page. See
> [`docs/ve-management.md`](ve-management.md) for the directory, tags, merge and the person model,
> and [`docs/ve-session-invitations.md`](ve-session-invitations.md) for the invite flow reached from
> Session Detail.

## Business logic lives in Core services, pages are thin wiring

- `CandidateActions/CandidateActionService` — mark failed, delete/no-show with immediate PII null,
  set FRN, mark paid manually, flag refund requested, create retest payment
- `Sessions/SessionActionService` — mark session completed + bulk `Tested` flip + felony-disclosure
  email fan-out, clear reschedule flag

Each is its own result-enum-returning, audit-logged, directly-unit-tested class
(`CandidateActionServiceTests`/`SessionActionServiceTests`), following the `VecSubmissionService`
shape from Phase 8.

The three email-sending actions (resend confirmation, ARRL Youth Program instructions, felony
disclosure instructions) were added to `CandidateNotificationService` instead of the new services,
per the spec's own "every email send should use this same engine" note — `CandidateEmailSendResult`
is their shared outcome enum. Two new `EmailTemplate` keys (`FelonyDisclosureInstructions`,
`ArrlYouthProgramInstructions`) seeded per-team by `EmailDefaultsSeeder`, same as every other
template.

## Known, accepted tensions / simplifications

- **The VE roster on session detail is read-only (2026-08-07).** Phase 9b shipped an "+ Add VE"
  button and a per-chip remove, backed by `VolunteerExaminerRosterService`. Both are gone, service
  and tests included. The tension this section used to describe as accepted — the manual edit is not
  "sticky" against `VolunteerExaminerSyncService`'s full reconciliation from ExamTools on every poll
  — was not a tension so much as the feature not working: an add or remove made here was undone on
  the next tick whenever ExamTools disagreed, which is *whenever the button was worth pressing*. Same
  reasoning that removed the walk-in and move-candidate actions (CLAUDE.md, "check whether ExamTools
  already does it"): change the roster in ExamTools and ingestion brings it across.
- A candidate's payment *row* in the UI shows one "primary" payment (most recent `Unpaid`, else most
  recent overall) even though a candidate can have multiple `Payment` rows (initial + retest) —
  matches the mockup's one-row-per-candidate table, but "Mark paid manually"/"Flag refund requested"
  only ever act on that one primary payment, not a specific one the user picked.

## Beyond the mockup

Nav also gained two small report/dashboard pages not in the mockup's four designed screens
(`VeRoster.cshtml` wrapping Phase 7's `VolunteerExaminerReportService`, and a VEC submission page
wrapping Phase 8's submission reporting + an inline mark-submitted action — that page was later
**folded into the Sessions list** (#56), where the same mark-submitted action now lives) — styled with the
same design-system components since they're plain reports, not something needing a fresh design
pass.

Session list/detail page authorization extends `[Authorize(Roles=...)]` to include `TeamAdmin`
alongside `SystemAdmin`/`SessionManager` (the 9a placeholder pages only had the latter two) —
applying `SessionAccessScope`'s already-documented TeamAdmin-is-a-superset-of-SessionManager rule to
real pages for the first time; every POST handler also independently re-checks
`SessionAccessScope.CanEdit` against the session's actual team (defense in depth, since a session ID
is a guessable route parameter).

**Note:** the original build also included "add walk-in candidate" and "move candidate to a
different session" — both were removed shortly after (2026-07-21) as redundant with ExamTools
itself; see the "Duplicative-with-ExamTools features removed" entry in CLAUDE.md's Known Constraints.

## Live-verified

Real browser click-through against manually-seeded test sessions/candidates (no live ExamTools data
in dev) covering every action that shipped: mark failed, create retest payment, add/remove VE, mark
session completed (confirmed the felony-disclosure gate skips quietly when SMTP isn't configured,
doesn't fail the whole action), delete/no-show with PII clearing, clear reschedule flag, VEC
submission toggle from both the detail page and the new dashboard page, and the light/dark theme
toggle.

## Find a candidate (2026-12-10)

Applicants → **Find a candidate** searches part of a name, an email address, or an FRN (digits and dashes both work) across every team the user works, newest session first, 50 at most; a result opens the candidate page. One definition: `CandidateSearch.MatchingSearch`. **Phone number is not searched because no phone number is stored on a candidate** — adding it means ingesting it from ExamTools first. A blank search lists nobody; a purged candidate has nothing left to match.

## Sessions list: select, and bulk actions (2026-12-19)

The list's last column is a checkbox per row, with a header box that ticks the whole page (not every
page: a page is at most 100 rows, and one POST is capped at the same). One selection feeds the
**Bulk actions** menu: *ARRL form for selected* (a GET, unchanged), *Cancel selected* and, for admins,
*Delete selected*. The items stay disabled until something is ticked.

- Row checkboxes belong to the ARRL GET form by id, since a form cannot wrap rows that hold their own
  forms. Cancel and delete confirm in a modal; `app.js` (`initSessionBulk`) keeps a copy of the ticked
  ids in each modal's form as hidden inputs, so the modal is already correct when it opens.
- `OnPostBulkCancel` / `OnPostBulkDelete` re-resolve and re-authorize **each id** with the same rule
  as the single-session handlers (`CanEdit`; `CanManageTeam`). Anything not allowed, already done or
  blocked is skipped and counted in one message (`ActionOutcomes.BulkSessions`).
- **Cancel keeps the money trail, delete does not.** The delete modal says so and points at Cancel.
- Not browser-verified when it shipped: the JS has no automated test, only the server side does.

## Cancel a session by hand (2026-12-19)

**Cancel session** on Session Detail (anyone who `CanEdit` the session) sets `Status = Cancelled` and
`CancelledUtc`, writes a `SessionCancelled` audit entry, and touches nothing else: payments, refunds and
candidates stay. It exists because Delete destroys the payment trail, and a session that took money but
never ran should be cancelled, not deleted (`SessionActionService.CancelAsync`).

- **Ingestion cannot undo it.** It only flips Active to Cancelled (for future sessions that vanish from the
  ExamTools feed) and never flips back. `SessionEventSchedulingService` then tears down the Zoom meeting
  and Discord event of any Cancelled session that still has one.
- A session already Cancelled answers AlreadyDone; the same method backs the list's *Cancel selected*.

## FCC status meter removed from the roster (2026-12-19)

The roster's *Application status* column (a three-segment meter of the FCC-side
`CandidateApplicationStatus`) is gone. It read as "ready to test" but meant "where is the FCC application",
and nobody looks at it after the exam; FCC status lives on the Applicant Status page. The **Payment**
column is the readiness signal. The withdrawn-candidates table still prints the status as text.
`SessionRosterNoFccMeterTests` keeps the meter from coming back.
