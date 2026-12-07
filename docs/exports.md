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

Not built: the ARRL session registration form (#590). See the issue for which of its fields can be filled.
