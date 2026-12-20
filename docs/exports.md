# Exports (#588, #590)

- **Applicant Status** has **CSV** and **Discord** buttons on each table (Pending FCC grant, Recently issued).
  Columns are exactly the on-screen ones (Team only when the picker shows it) and the file honours the team
  picker. Built by `TableExport` from the page's own row values, so an export cannot drift from the table.
  - The "Markdown" output is column-aligned text inside code fences, **not** a pipe table: Discord does not
    render Markdown tables. Long lists are cut into blocks under Discord's 2,000-character cap, each repeating
    the header — paste one block per message. Backticks in names are replaced so a name cannot close the fence.
  - It carries candidate names and FRNs (FRN is public FCC data) — for a private channel.
- **Sessions** has **Export CSV** (top right): every session matching the current filters, all pages, oldest
  first. Date/time are Eastern (the date a person would write down, not the UTC date). Session facts only — no
  candidate data is read. The Zoom link column is the join link; ExamTools' public registration URL is not
  stored, so it is not included.
- CSV cells go through `CsvExport.Field` (spreadsheet-formula neutralised, UTF-8 BOM for Excel).

## ARRL session registration form (#590)

**Sessions → ARRL form** downloads ARRL's text form filled in for the *upcoming, non-cancelled* sessions matching
the current filters (or, with **ARRL form for selected**, just the rows ticked in the list's select column; ticks win over
the filters, only cover the page on screen, and are still limited to what the user may see), for **one team** (it carries that team's sponsor and contact). The earliest session is item 1;
the rest go under item 4 (ARRL allows up to a year of dates). Times are Eastern. Standing answers live in
**Team Settings → ARRL session listing** (sponsor, contact name/call/phone/email, city/state/ZIP, walk-ins) as
free text — the contact name is printed as typed, so changing it is one field. It refuses, naming what is missing,
rather than producing a half-empty form.

- Item 6 uses the labels of ARRL's *online* form: Exam Location "Online", Address 1 "Online Exam", city/state/ZIP,
  and **VE Team's website/page** = the team's HamStudy sessions search
  (`hamstudy.org/sessions/<team code>/all?includeFull=1`). The text form has no website field; the online one does.
- Items 9-14 (materials, envelopes, supplies, proposed VE team) are left as ARRL's blanks.
- Storage is nine nullable columns on `Team` (migration `ArrlListingDetails`, additive; rollback is the pre-deploy snapshot).
