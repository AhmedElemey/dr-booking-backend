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
