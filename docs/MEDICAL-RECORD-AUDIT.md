# The medical-file audit log

Every open of a patient's medical file and every change to it is written to `medical_record_accesses`, one row per
event, and a clinic's admin can read its own rows back. The table is append-only at the database level, not only in
code. It is the answer to "who opened or changed this file, and when", which the clinic needs before a real patient
file exists and which law 151/2020 asks for.

## What a row holds

| Column | What it is |
| --- | --- |
| `id` | Row id |
| `clinic_id` | The clinic the event belongs to. The read endpoint filters on it, so one clinic never sees another's trail |
| `patient_user_id` | Whose file it was |
| `family_member_id` | Set when the event was about a family member's file rather than the account holder's |
| `resource_id` | The entry, chart row, medical-info row or attachment the event was about |
| `resource` | `PatientRecord`, `Entry`, `Attachment`, `MedicalInfo`, `Chart`, `Prescription`, `Consent` |
| `actor_user_id` | Who did it: a doctor, clinic staff, or the patient themselves |
| `action` | `Viewed`, `Created`, `Updated`, `Deleted`, `Uploaded`, `Replaced`, `Downloaded` |
| `created_at` | When, UTC |

There is no foreign key to the record a row describes, on purpose: a deleted entry's trail stays. The only foreign key
is the actor, and it restricts, so a user with history cannot be deleted out from under the log.

## What writes a row

| Request | Row |
| --- | --- |
| `GET /api/v1/dashboard/patients/{userId}` | `PatientRecord` `Viewed`, one row per open of the file, not one per entry in it |
| `PUT /api/v1/dashboard/patients/{userId}/medical-info` | `MedicalInfo` `Updated` |
| `POST /api/v1/dashboard/patients/{userId}/records` | `Created`, named `Entry`, `Prescription`, `Consent` or `Attachment` by the entry's kind |
| `PUT /api/v1/dashboard/records/{id}` | `Updated` |
| `DELETE /api/v1/dashboard/records/{id}` | `Deleted`, written before the row goes |
| `PUT /api/v1/dashboard/records/{id}/attachment` | `Uploaded` for a first file, `Replaced` for a new version of one |
| `GET /api/v1/dashboard/records/{id}/attachment` | `Downloaded`, written only after the file is actually opened, so a missing file is not a download |
| `GET /api/v1/dashboard/patients/{userId}/chart` | `Chart` `Viewed` |
| `POST /api/v1/dashboard/patients/{userId}/chart` | `Chart` `Created` |
| `PUT /api/v1/dashboard/chart/{id}` | `Chart` `Updated` |
| `DELETE /api/v1/dashboard/chart/{id}` | `Chart` `Deleted` |
| `GET /api/v1/me/records` | `PatientRecord` `Viewed`, one row per clinic and family member actually shown; a patient with nothing shared writes nothing |
| `GET /api/v1/me/records/{id}/attachment` | `Attachment` `Downloaded` |

## Who can read it

`GET /api/v1/dashboard/patients/{userId}/access-log?page=&pageSize=` returns the trail newest first, `pageSize` at most
100.

- Clinic admin only: reception, a doctor and a patient all get `403`.
- Clinic-scoped: another clinic's admin gets `404` for a patient outside their scope, and rows from another clinic are
  never returned even for a patient both clinics have seen.
- A patient is in scope once the clinic has an appointment with them, the same rule as the rest of the patient file.

The dashboard shows it on the patient page as an access panel: action, resource, who and when, paged with "load more".
The panel is rendered for a clinic admin only, and the backend refuses everyone else whatever the browser shows.

## Why it cannot be quietly rewritten

`medical_record_accesses` carries database triggers that raise on `UPDATE`, `DELETE` and `TRUNCATE`, so no application
bug, no SQL editor session and no later code path can edit or remove a row. The API has no endpoint that updates or
deletes one, and nothing in the application prunes the table.

## What it does not record

- Before and after values: a row says which entry changed and how, not what it said before the change.
- The content of a deleted entry. The trail survives the entry; the entry does not.
- IP address or user agent: the row names the signed-in user, not the device.
- Listing patients (`GET /api/v1/dashboard/patients`) or reading an appointment: only the medical file itself is in
  scope, so only touching it writes a row.

## How it is checked

- `tests/Moonlight.Tests/MedicalRecordAccessTests.cs`: every open and change writes its row, the trail is newest first
  and paged with its total, only a clinic admin reads it, another clinic's admin gets `404`, a family member the clinic
  never booked for is invisible, rows cannot be updated or deleted, and a patient with nothing shared opens their
  records without a row.
- `tests/Moonlight.Tests/DashboardIsolationTests.cs` and `tests/Moonlight.Tests/RecordWritePermissionTests.cs`: the
  trail never crosses a clinic boundary, and the write rules around it hold.
- `tests/Moonlight.Tests/SwaggerTests.cs`: the endpoint stays in the documented surface.
