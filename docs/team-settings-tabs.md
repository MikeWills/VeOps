# Team Settings tabs

Team Settings (`/Admin/TeamSettings`) had grown to about twenty sections in one scroll, so a setting was
hard to find. It is split into five tabs. Nothing about what a setting does changed.

| Tab (`?tab=`) | Sections |
|---|---|
| Connections (`connections`, the default) | Integrations (mute switches), ExamTools, Zoom, Discord, Square, Payment link purge |
| Sessions (`sessions`) | Default VEC, Default session identifier, Default event name, Default maximum participants, Session text |
| Booking (`booking`) | Candidate booking, In-person locations, Youth-rate confirmation page |
| VEC (`vec`) | Settings that belong to one particular VEC: ARRL session listing, ARRL submissions |
| Email (`email`) | Volunteer examiners (VE email), Email logo, SMTP, Email settings |

## How it works

- **The server renders only the open tab.** `?tab=` picks it; an unknown or missing value is Connections
  (`TeamSettingsModel.ActiveTab`). No JavaScript, so a link can point straight at a tab.
- **A save returns to its tab.** Every form carries a hidden `Tab` field and every handler redirects with
  `tab = ActiveTab`. (`asp-page-handler` drops the query string, which is why the field is needed.)
- **The team picker, the red "Integrations muted" banner and the Team ID line stay above the tabs**, so
  they show on every tab.
- **Links from other pages** name the tab: Submit to VEC points at `vec`.

## Where a new setting goes

- A credential or switch for an outside service: **Connections**.
- Something a new session starts with: **Sessions**. (Default VEC lives here because it is a session
  default, even though it is a choice of VEC.)
- **VEC** is for settings that only make sense for one VEC. When another VEC gets settings of its own, it
  gets its own heading inside this tab rather than a tab of its own: a tab per VEC would grow the bar for
  teams that only work with one or two.
- Add the section inside that tab's `@if` in `TeamSettings.cshtml`, with the hidden `Tab` field beside
  the hidden `TeamId`, and have the handler redirect with `tab = ActiveTab`.

## System Settings

`/Admin/SystemSettings` has the same tabs (2027-01-02), built the same way, with four of them:

| Tab (`?tab=`) | Sections |
|---|---|
| Email (`email`, the default) | System Email, Test Mode |
| Schedule (`schedule`) | ULS Polling, Session Ingestion |
| Retention (`retention`) | PII Retention, Record Retention |
| Banner (`banner`) | System Banner |

Retention, schedule and test mode used to be one form. **Each now has its own handler, and a handler must
pass the stored values for everything its tab does not show.** A retention box that arrives blank means
"keep forever", so a shared save would clear the retention windows from a tab that never displayed them.
