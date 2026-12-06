# Clinic team: staff records

Status: PR 1 of the clinic team work (2026-12-05). The staff record is the source of truth for who works at the clinic.
Salary is a stored number only: nothing here computes, deducts or pays anything.

## Tables

| table | holds |
|---|---|
| `staff_members` | one row per person on the team: name, job title, phone, monthly salary, hiring date, end date, status, optional link to a membership, notes |
| `staff_salary_history` | every salary the record has had: one row on create and one per change, with the admin who changed it and the date it took effect. One row per date, so a second change on the same day rewrites that day's row |
| `clinic_audit_log` | what was done to a staff record: actor, action, entity, before and after JSON, optional reason |

All three carry `clinic_id` (FK to `clinics`, cascade delete) and a query filter on the clinic scope, so a query
written without a `Where` still reads one clinic only.

- `staff_members`: unique `(clinic_id, membership_id)` where `membership_id` is not null, index `(clinic_id, status)`,
  check `ended_on is null or ended_on >= hired_on`.
- `staff_salary_history`: unique `(staff_member_id, effective_from)`.
- `clinic_audit_log`: index `(clinic_id, entity, entity_id, created_at)`. The code writes it and never updates or
  deletes it, and its clinic foreign key is `Restrict`: deleting a clinic does not take the audit trail with it.

Migration: `AddClinicTeamFoundation`. Additive: no existing table is touched.

## Routes

All under `/api/v1/dashboard/staff`. JSON is camelCase, money is `monthlySalaryEgp` in EGP, dates are `yyyy-MM-dd`,
`status` is `Active` or `Left`.

| route | does |
|---|---|
| `GET /staff?status=&q=&page=` | the team, active and left; total in `X-Total-Count` |
| `POST /staff` | add someone, with or without a login; writes the first salary row and an audit row (201) |
| `GET /staff/{id}` | one record |
| `PUT /staff/{id}` | name, job title, phone, notes, hiring date, salary; a salary change adds a history row, and moving the hiring date moves the first row with it |
| `POST /staff/{id}/end` | `{ endedOn, reason }`: status `Left`; the record and its history stay |
| `POST /staff/{id}/reactivate` | clears `endedOn`, status `Active` |
| `PUT /staff/{id}/link` | `{ membershipId }`: point the record at the account this person signs in with |
| `DELETE /staff/{id}/link` | drop the link; the account is untouched |
| `GET /staff/linkable` | memberships of this clinic with no staff record yet |
| `GET /staff/{id}/salary-history` | every salary, newest first |
| `GET /staff/{id}/audit` | what was done to this record, newest first |

There is no hard delete: someone who leaves is ended, not removed.

## Permissions

- Clinic admin only. The controller is gated to `Roles.ClinicStaff`, and every handler then asks for a clinic admin,
  so reception that is not an admin gets `403`, a doctor `403` at the role gate, a patient `403`, anonymous `401`.
- A platform admin has no way in: the platform routes do not reach this controller, and no console session opens a
  clinic dashboard.
- An id belonging to another clinic is `404 NOT_FOUND`, never `403`: the scope answers before the record is looked up.
  A membership of another clinic cannot be linked (`404`), and a membership already linked to another staff record in
  the same clinic is `409 STAFF_LINK_EXISTS`.
- Salary and phone are returned to the clinic admin only. There is no employee-facing staff endpoint.

## Feature flag

`teamManagement`, per clinic, default `false` in `clinic.config.json`, `clinic.config.demo.json` and the schema. With
the flag off every route answers `403 FEATURE_DISABLED`, like every other `[RequireFeature]` route in this backend.

## Not in this PR

Attendance and work schedules; advances, payroll adjustments and payslips; expenses and receipts; the `clinicFinance`
flag; any employee-facing endpoint; any report.

## Attendance

- The clinic side (`/api/v1/dashboard/attendance`) is clinic admins only. The person's own side (`/api/v1/me/attendance`) sits behind the same `teamManagement` switch and reads only the record linked to the signed-in account.
- `/me/attendance` answers clinic staff only. A doctor who is also linked to a staff record does not get it in this version: that is deliberate, the doctor's own view is the agenda. Adding doctors to it later is a role-gate change, not a data change.
- Only a person whose record is `Active` can clock in or out, themselves or through an admin.
- An admin corrects a day by sending `at` (the instant to record) and `reason` with a check-in or a check-out. `at` is a date-time that carries its offset (`2026-03-02T10:00:00Z`, or `+02:00` for clinic wall-clock); one without an offset is refused, because the server would otherwise read it as its own clock. A correction without a reason is refused, a correction in the future is refused, and a correction whose instant falls inside an entry the person already has is refused (`409 INVALID_TRANSITION`) so the day's hours cannot be counted twice. Every correction writes a clinic audit row with the reason.
- A person who has left can still be clocked out: closing the entry they left open is the fix. Clocking them in is still refused.
- Days in the clinic's holiday list are not counted as absences, and today is never an absence yet.

## Payroll: payslips

One payslip per person per month, recorded and never paid from here. Clinic admins only, behind the same `teamManagement`
switch as the staff records and the advances.

| table | holds |
|---|---|
| `payslips` | the month: year and month, the salary it was built on, the bonus and deduction totals, the advance instalment, the net, the status (`Draft`, `Finalized`, `Paid`), the day and way it was paid, and the last reopen with its reason |
| `payslip_lines` | one bonus or deduction on a payslip: kind, amount, and the reason the admin wrote |

- `payslips`: unique `(clinic_id, staff_member_id, period_year, period_month)`, index `(clinic_id, period_year, period_month)`,
  checks `period_month between 1 and 12`, `base_salary_egp >= 0`, `net_egp >= 0`, `advance_instalment_egp >= 0`. The staff
  foreign key is `Restrict`: ending someone's record does not take their payslips with it.
- `payslip_lines`: check `amount_egp > 0`, index on `payslip_id`, foreign key to `payslips` `Restrict`.
- `staff_advance_repayments` gains `cancelled_at`, `cancelled_reason` and `cancelled_by_user_id`: reopening a payslip
  stops its instalments counting without deleting the trail.

Migration: `AddPayslips`. Additive: three columns on an existing table and two new tables.

### Routes

All under `/api/v1/dashboard/payslips`. Money is EGP, the month is `year` and `month` (a calendar month in clinic time).

| route | does |
|---|---|
| `GET /payslips?staffMemberId=&status=&year=&month=&page=` | the clinic's payslips, newest month first; total in `X-Total-Count` |
| `POST /payslips` | open the month's draft; the base is the salary in force at the end of that month (201) |
| `GET /payslips/suggestion?staffMemberId=&year=&month=` | the month's attendance: days expected, days absent, minutes late, and the deduction one day's pay per absent day would mean. `noteCode` is `noSchedule` or `attendance`, the sentence the dashboard words itself; `note` carries the English sentence for an older client |
| `GET /payslips/{id}` | one payslip with its lines and the instalments it took |
| `PUT /payslips/{id}` | the note on a draft |
| `POST /payslips/{id}/lines` | a bonus or a deduction on a draft, with a reason (201) |
| `POST /payslips/{id}/lines/{lineId}/cancel` | `{ reason }`: cancel a line on a draft; the row stays and the sums ignore it |
| `POST /payslips/{id}/finalize` | `{ advanceInstalmentEgp }` optional: close the month, sum the lines, take the advance instalment, write the audit row |
| `POST /payslips/{id}/mark-paid` | `{ paidOn, method }`: `Cash` or `Transfer`, recorded only |
| `POST /payslips/{id}/reopen` | `{ reason }`: back to a draft, the instalments stop counting |
| `GET /payslips/{id}/print` | the printable page (`text/html`), printed or saved as a PDF from the browser |

### Rules

- Recorded, not paid: finalize, then mark paid with a day and a way. Nothing is transferred, and no message is sent.
- The salaries figure is base plus bonuses minus deductions, before advances (decision 5). An advance is not an expense.
- The advance instalment is capped so the net never goes below zero. What does not fit stays owed on the advance and the
  next month takes it. Each instalment is a `staff_advance_repayments` row pointing at the payslip, never a new money-out
  line. An advance paid back in full goes `Closed`.
- The instalment is the admin's figure when one is sent, never more than is still owed and never more than the month can
  carry; left out, the month takes as much as it can carry. Only advances given by the end of that month are taken from.
- A finalize runs in one transaction under a lock on the person's staff row, so two finalizes (the same month, or two
  months of the same person) and a cancel of one of their advances cannot read the same balance and both write. The status
  is a concurrency token, so the second writer is refused rather than double-charged.
- Deductions are always manual, one line each with a reason. Lateness and absence are a report and a suggestion; nothing
  is deducted automatically.
- A finalized payslip reopens with a reason, goes back to a draft, and its instalments stop counting: the advance owes
  them again and goes back to `Open`. The cancelled instalment rows stay with the reason.
- One payslip per person per month, and never a month after the current one. A salary raise dated after the month does not
  move a payslip that was already opened.
- The printable payslip is for printing only. It is not sent over WhatsApp or any other message.
- An id of another clinic is `404 NOT_FOUND`, never `403`. The person themselves has no route here, and a platform admin
  has no way in.

### The salaries expense

`mark-paid` writes one row in the system salaries category in the same transaction as the payment, linked by
`payslip_id` and dated the day the money left. Its amount is the month before advances (base plus bonuses minus
deductions), because an advance is not an expense: it was money out the day it was handed over. A reopen voids that row
with the reason the admin gave. The row belongs to its payslip, so `POST /expenses/{id}/void` refuses it: reopen the
payslip instead.

## Expenses and money out

What the clinic spent, and what left it, behind `clinicFinance` (per clinic, default `false`, its own switch: a clinic's
books are its own). Clinic admins only.

| table | holds |
| --- | --- |
| `clinic_expense_categories` | one row per kind of spending, per clinic: the owner's five (`إيجار`, `خامات`, `مرتبات`, `صيانة`, `أخرى`) created the first time a clinic reads them, plus whatever the clinic adds. `مرتبات` is the system one |
| `clinic_expenses` | amount, the day it was spent, a note, the category, `Recorded` or `Voided`, `payslip_id` on the automatic salaries row, and the receipt: its key, content type, the name the admin gave it, its size and when it was attached |

| route | does |
| --- | --- |
| `GET /expenses?from=&to=&categoryId=&status=&page=` | the clinic's expenses, newest first; total in `X-Total-Count` |
| `POST /expenses` | `{ categoryId, amountEgp, spentOn, note }` (201). The salaries category is refused: payroll writes that row |
| `GET /expenses/{id}` | one expense |
| `POST /expenses/{id}/void` | `{ reason }`: the row stays, marked voided, and stops counting as money out |
| `GET /expenses/categories` | the clinic's categories, with the five defaults created the first time they are read |
| `POST /expenses/categories` | `{ name }`: a category of the clinic's own; a name already in use answers `409 EXPENSE_CATEGORY_EXISTS` |
| `GET /expenses/money-out?from=&to=` | the money-out view; this month when the range is left out |
| `PUT /expenses/{id}/receipt` | multipart `file`: pdf, jpg or png, at most 10 MB, the type read from the bytes. A second upload replaces the first |
| `GET /expenses/{id}/receipt` | the file itself, through the authorized route with the bearer token |

### Money out

- An advance counts on the day it was handed over (`given_on`), and a cancelled one never does.
- A payslip counts by its net, on the day it was marked paid (`paid_on`).
- An expense counts on the day it was spent, without the automatic salaries rows, because the payslip's net is already
  that money.
- The answer carries a total for each type, a total per category, and a line for every month in the range, so a range
  reads month by month.
- Nothing is deleted. A mistake is voided with a reason, in the clinic audit, and the row keeps its place in the trail.
- An id of another clinic is `404 NOT_FOUND`, never `403`, and the category a row is recorded in must be the clinic's own.

### Receipts

- The file goes into the private record bucket (`Storage:RecordsPath`, the same one patient attachments use), so the
  nightly file backup carries it too: a receipt is in the backup set, and a restore brings it back with the patient files.
- It is read back through `GET /expenses/{id}/receipt` with the bearer token, `private, no-store`. The bucket is not
  reachable from a browser, so there is no link to leak.
- Attaching a receipt and replacing one are both written to the clinic audit (`receiptAttached`, `receiptReplaced`) with
  the key, the name and the size of what was there before and what replaced it.
- Replacing a receipt does not delete the old file: it stays in the bucket and its key stays in the audit row. Only a file
  written by a failed save is removed.
- A voided expense and the automatic salaries row have no receipt route: `409 INVALID_TRANSITION`.
