# ExamTools session definition: every field we know of

Mike, 2026-12-11, while adding the maximum-participants box to Create sessions: *"make a record of every
single option so we can add things as necessary."* This is that record. A **session definition** is what
ExamTools' New Session form posts (`POST /api/veUser/addEditSession`) and what
`GET /api/veUser/addEditSession/{id}` returns. VeOps creates a session by copying the team's newest online
session and sending only the fields below marked **sent**
(`ExamToolsSessionTemplate.FormFields`, a whitelist on purpose: a field ExamTools adds later is left out until
someone has looked at it).

**How sure each line is.** *Read live* means the field name came from a real definition read from ExamTools on
2026-12-10 (HRCC). *In the whitelist* means VeOps already sends it, so the name works, but what it means is
inferred from the name. Nothing here was confirmed with ExamTools. **Adding a field to a form is one line in
`FormFields` plus a parameter on `ExamToolsSessionTemplate.BuildBody`**, which is exactly how the maximum
participants and the session identifier were added.

## Fields VeOps sends (copied from the newest session unless a source is named)

| Field | What it is | Where VeOps gets the value |
|---|---|---|
| `_id` | Definition id. `null` is what makes the call a create. | Always `null` |
| `team` | The team's ExamTools object id | Copied |
| `teamLoc` | Saved in-person location id | Copied; set from a saved `TeamLocation` for in-person bookings |
| `vec` | VEC code, e.g. `arrl`, `cavec` | Copied; the template is the newest session *for the VEC chosen on Create sessions (one session or a series), else the team's default VEC* |
| `teamLeadCallsign` | The lead's call sign | The lead's linked VE record for booked sessions; copied otherwise |
| `summary` | Event name | Create sessions: Event name (both forms); empty keeps the copied one |
| `duration` | Length in **seconds** | Create sessions: Length (min) × 60 |
| `start_date` | UTC start, `yyyy-MM-ddTHH:mm:ss.fffZ` | Create sessions / the series pattern |
| `time_zone` | Zone the session is shown in | Copied |
| `online_session` | Remote vs in-person | Copied; `false` when a saved location is applied |
| `schedule_only` | Listing-only session (inferred from the name) | Copied |
| `prereg_required` | Registration must happen first (inferred) | Copied |
| `invite_only` | Not publicly listed (inferred) | Copied |
| `no_pin` | Skips the 4-digit PIN (inferred) | Copied |
| **`max_participants`** | **Seat limit. `0` appears to mean no limit** (sample definitions carry `0`; not confirmed) | **Create sessions: Maximum participants; empty falls back to the team default (Team Settings → Sessions), then the copied value** |
| `elements` | Exam elements offered (array) | Copied |
| `test_fee` | Exam fee, dollars | Copied |
| `city`, `state`, `zip` | Place, for in-person | Copied; from the saved location when one is applied |
| `address`, `formattedAddr`, `location`, `geoPoint` | In-person address pieces. The live definitions also carry `formatted_addr`, a second spelling that VeOps does not send | Copied; from the saved location when one is applied (`formattedAddr` is blanked then, as it is empty on every real in-person session read) |
| `emailRegistrationName`, `externalRegistrationLink` | Registration by email or an outside link (inferred) | Copied |
| `cveNotification`, `contactEmail` | Notification / contact (inferred) | Copied |
| `interval` | Meaning not known; it is in the whitelist so it is copied as-is | Copied |
| `description` | Free text | Copied |
| `notes` | "Publicly visible notes" (Markdown) | The team's standard text wins when set (`Team.SessionPublicNotes`) |
| `emailText` | "Notes for applicant (email)" (Markdown) | The team's standard text wins when set (`Team.SessionApplicantNotes`) |
| **`extId`** | **"Session Identifier (optional)".** Teams use it for whose session it is. Read live: `KM6Z`, `KM6Z-AD2GX`, `W9NB` | **Team default (`Team.DefaultSessionIdentifier`), changeable per session on Create sessions** |

## Fields VeOps does not send

Server bookkeeping that must not go back in a create. Read live except where noted.

| Field | What it is |
|---|---|
| `created`, `modified` | Timestamps |
| `owner`, `ownerDoc` | Who made it |
| `teamDoc`, `instanceDoc` | Embedded copies of the team and the session instance |
| `__v` | Mongo version counter |
| `id` | A copy of `_id` (read live) |
| `teamId` | The team's short code, e.g. `HRCC` (read live) |
| `formatted_addr` | Second spelling of the address string (read live); see above |
| `extId` on the *list* | `GET /api/veUser/sessions` returns a thin `sessionDef` (`_id`, `summary`, `duration`, `online_session`, `schedule_only`, `test_fee`, `elements`, `max_participants`, `team`, `teamId`, `extId`, `teamLeadCallsign`) and a session-level `vec`, `date`, `state`, `applicantCount` |

## Options on New Session that this list may be missing

Anything the ExamTools form shows that is not above has not been read yet. The way to find it: with a session
open in ExamTools' own New Session form, watch the `addEditSession` request in the browser's network tab and
compare its body to the tables above. A field in the body and not in these tables is new: add it here first,
then to `FormFields`.
