# The packaging data workflow

What is in place for submitting packaging data, and why it is shaped this way. Read this before changing the Packaging
module (`WasteSubmitRegPackaging.Packaging`).

**This is a sample, not a contract, except for uploading a file.** It is the whole workflow, built thin, so that each
screen the team adds fills in a step that already has a place. It is expected to change. When a requirement doesn't
fit, change the shape and this page in the same pull request. Don't work round it with a flag, an extra status or a
side table.

**Published, and so in the v1 contract:** the four endpoints [uploading a file](#uploading-a-file) uses. Their JSON
can gain fields, but nothing in it is renamed or removed. Everything else is still a sample, hidden in deployed
environments.

| Published endpoint | Called by |
|---|---|
| `POST /packaging/submissions/file-uploads` | The frontend, to start an upload |
| `POST /packaging/submissions/{packagingSubmissionId}/file-sent` | The frontend, when the uploader has the file, and each time it asks for the result |
| `GET /packaging/submissions/{packagingSubmissionId}` | The frontend, for the status and the next step |
| `POST /packaging/file-uploads/{fileId}/scan-result/{token}` | The CDP uploader, with the result |

- [The packaging data workflow](#the-packaging-data-workflow)
  - [The journey](#the-journey)
  - [The three tables](#the-three-tables)
  - [The status](#the-status)
  - [The next step](#the-next-step)
  - [Uploading a file](#uploading-a-file)
    - [One upload at a time, and a time limit for its result](#one-upload-at-a-time-and-a-time-limit-for-its-result)
  - [Validating a file](#validating-a-file)
    - [Errors and warnings](#errors-and-warnings)
  - [Writing the submitted file's rows](#writing-the-submitted-files-rows)
  - [Resubmission and the fee step](#resubmission-and-the-fee-step)
  - [What is a placeholder, and what is left out](#what-is-a-placeholder-and-what-is-left-out)
  - [Adding a step](#adding-a-step)
  - [If the CSV file is replaced by screens](#if-the-csv-file-is-replaced-by-screens)

## The journey

| The user | What the API records |
|---|---|
| Clicks a submission period tile | Nothing. The tile reads `GET /packaging/submissions?...`; a 404 `packaging.not_started` means not started |
| Reads "before you start" and continues | Nothing. It is navigation |
| Starts a file upload | **The submission is created here**, with cycle 1 and a file row |
| Sends the file to the uploader | When it was sent, and when to stop waiting for its result. No other upload can start until then |
| Waits while the file is scanned and validated | The uploader's callback records where the file is. Validation then records its result. No callback in time: the file is `Failed` |
| Fixes errors, reads warnings | A new upload is a new file row. Nothing else changes |
| Pays the fee (resubmissions only) | The payment reference, on the cycle |
| Declares and submits | The file submitted, by whom, on the cycle. Status `SubmittedToRegulator` |
| (Nothing: in the background) | The submitted file's rows, in `pkg_packaging_data_row`, and when, on the cycle. See [Writing the submitted file's rows](#writing-the-submitted-files-rows) |
| (The regulator decides) | The decision, on the cycle. Status `AcceptedByRegulator` or `RejectedByRegulator` |
| Uploads again after a decision | A new cycle |

**Why the submission is created at the first upload, not before:** until then there is nothing to record, and the
upload is the first moment something outside the user's browser (the uploader) needs a row to report to. No row is
left behind by someone who only looked. EPR does the same today. It is get-or-create: a unique index allows one
submission per submitter and submission period.

## The three tables

| Thing | Table | One row per | Records |
|---|---|---|---|
| Submission (`PackagingSubmission`) | `pkg_packaging_submission` | Submitter and submission period | Who, which period (`submission_period_id`, the period's id), and the one status |
| File (`SubmissionFile`) | `pkg_submission_file` | Upload | The file name, where it is in S3, and what validating it found |
| Cycle (`SubmissionCycle`) | `pkg_submission_cycle` | Pass from upload to the regulator's decision | The file submitted, by whom, the payment reference, the decision |

- The **submitter** is an organisation, plus a compliance scheme id when a scheme submits for its members.
- The **cycle** is the unit that repeats. Cycle 1 is the first submission. A resubmission is cycle 2, 3 and so on, so
  it never overwrites what went before, and the rows are the history: there is no separate history table.
- The three are one aggregate. They are always loaded and saved together, and every change goes through a method on
  `PackagingSubmission`.
- A fourth table, `pkg_packaging_data_row`, holds the rows of submitted files. It is not part of the aggregate: a
  file can have very many rows, so they are written and read in bulk, never loaded with the submission.

## The status

One status, on the submission, in the terms EPR uses today:

```
(no row)             --start upload-->  InProgress            (cycle 1)
InProgress           --submit-->        SubmittedToRegulator
SubmittedToRegulator --Accepted-->      AcceptedByRegulator
SubmittedToRegulator --Rejected-->      RejectedByRegulator
Accepted / Rejected  --start upload-->  InProgress            (the next cycle)
```

There is no status for "file uploaded", "has errors" or "fee paid". Those are facts on the file and the cycle, and
the next step is worked out from them.

## The next step

`PackagingSubmission.NextStep(now)` says what the producer has to do next. Every read and every command returns it as
`nextStep`, and **the frontend routes on it**. The frontend never works the step out from other fields.

| `nextStep` | When | Which cycles |
|---|---|---|
| `UploadFile` | No file has been sent yet, or the last one was rejected by the uploader or failed (no result in time) | Every cycle |
| `AwaitFileCheck` | A file was sent and its result is awaited, or it is stored and being validated | Every cycle |
| `FixErrors` | The latest file has errors | Every cycle |
| `PayResubmissionFee` | The latest file is valid and no payment reference is recorded | Resubmissions only |
| `SubmitToRegulator` | The latest file is valid, and on a resubmission the payment reference is recorded | Every cycle |
| `null` | Nothing for the producer to do. The status says why | |

- A producer step can only be taken when it is the next step; otherwise the API answers 409
  `packaging.step_not_available`. So the order of the journey is enforced in one place.
- A new upload is allowed at any point in an open cycle, whatever the next step is, **except while a file is being
  uploaded**: see [One upload at a time](#one-upload-at-a-time-and-a-time-limit-for-its-result).
- The "latest file" is the newest upload a file was sent for. An upload that has only been started (the upload page
  was shown) isn't one, so showing that page doesn't change the next step or hide a file that has been checked.
- **An upload and a submit that overlap can't both be saved.** The second to save gets 409
  `packaging.concurrent_change` and the caller reloads. Without this, the file submitted might not be the latest
  file. It works because the version check is on the submission's own row, and every upload that adds a file
  changes that row (`upload_count`). So does a file being sent (step 4 of [Uploading a file](#uploading-a-file)),
  which is when an upload becomes the latest file: it can't overlap a submit either. `upload_count` is only there
  for this, and its value isn't used. An upload that reuses a file not yet sent adds nothing, and doesn't need to:
  until it is sent it isn't the latest file. A new aggregate method that only adds or changes a file or cycle row is not checked this way:
  if it must not overlap another step, it has to change the submission row too.
- Warnings don't block. The view carries the latest file's `warningCount`, and the frontend shows the warnings before
  the submit page.
- A first submission uses three or four of the five values. `PayResubmissionFee` only appears after an earlier cycle
  was accepted.

## Uploading a file

Files are uploaded through the [CDP uploader](https://portal.cdp-int.defra.cloud/documentation/how-to/file-upload.md),
which scans them and puts clean ones in S3. It tells this API the result with its callback.

```
1. Frontend -> API        POST /packaging/submissions/file-uploads       (API key and producer headers)
                          <- packagingSubmissionId, fileId, callbackPath
2. Frontend -> uploader   POST /initiate  { s3Bucket, redirect, callback: <this API's URL> + callbackPath,
                                            metadata: { uploadReference } }
                          <- uploadUrl
3. Browser  -> uploader   the user posts the file to uploadUrl. The form's file input is named "file"
4. Frontend -> API        POST /packaging/submissions/{id}/file-sent  { fileId }, when the uploader sends the
                          browser back
                          <- the submission. The first call records that that file was sent
5. Uploader -> API        POST <callbackPath>  { form: { file: { fileStatus, filename, s3Bucket, s3Key, errorCode } },
                                                 metadata: { uploadReference } }
6. Frontend -> API        step 4 again, until nextStep is no longer AwaitFileCheck
```

### One upload at a time, and a time limit for its result

A file row that is `Uploading` is at one of two stages, told apart by `sent_at`:

| Stage | Means | Starting another upload |
|---|---|---|
| Not sent (`sent_at` is null) | The upload page was shown. No file has gone to the uploader, as far as this API knows | Allowed: the same row is offered again |
| In progress (`sent_at` is set) | The frontend said the file was sent (step 4). Its result is awaited | Refused: 409 `packaging.upload_in_progress`, with the submission's id in `packagingSubmissionId`, so the frontend can show its waiting page |

- **The time limit runs from when the file was sent.** Step 4 sets `times_out_at`, `Packaging:UploadTimeoutSeconds`
  later (240 by default). If the uploader hasn't reported by then, the file is `Failed`, the next step is
  `UploadFile`, and another upload can start.
- **A report that comes after the limit is ignored.** It is answered 204, so the uploader doesn't send it again, and
  the file stays `Failed`. The file may be in S3; nothing here refers to it.
- **`Failed` is saved by the next command that looks at the upload** (start, file-sent, the callback), since nothing
  runs on a timer. A read saves nothing, but works the same answer out from `times_out_at`, so `nextStep` and the
  file's status are right from the moment the limit passes.
- **An upload that is never sent has no time limit.** It is the form nobody used, and the next upload takes its row.
- **A caller can abandon the upload it started, if no file was recorded as sent for it.** Step 1 takes an optional
  `abandonedFileId`. It is for a frontend that can't say whether a file went to the uploader: the user's session
  had ended when they sent the upload form, so the frontend never called step 4, and it sends the user back to the
  upload page to choose the file again. If that file is the newest upload and is not sent, it is `Failed` and step 1
  adds a new row with a new callback path, instead of offering the same row again. So a report the uploader still
  sends for the abandoned upload is ignored (the row is no longer `Uploading`) and can't be taken for the result of
  the upload started since. Any other file named is left alone.
- **An abandoned upload is never the latest file.** It is the one `Failed` row with no `sent_at`. `latestFile` and
  `nextStep` are as they were before it: a file checked earlier is still ready to submit.
- **Step 4 names the file, and only the newest upload can be marked.** The waiting page calls it each time it asks,
  and an old waiting page can be reopened at any time. A call for a file that already has a result, or for any file
  but the newest upload, changes nothing and returns the submission. Without the file id, a page still asking about
  a checked file would mark a newer, unused upload as sent, and hide the checked file behind it.
- **Sending a file is refused once the cycle is submitted** (409 `packaging.upload_not_allowed`), and the uploader's
  report for such a file is ignored. That is an upload page left open in one tab while the checked file is submitted
  from another.
- **What this API can't see:** a file still travelling from the browser to the uploader. Until step 4, a second tab
  can still be given a form. `uploadReference`, below, is what tells the two tabs apart.

- **How the callback finds its submission:** the callback path is made for one upload and contains this API's file id
  (`/packaging/file-uploads/{fileId}/scan-result/{token}`). A file row belongs to one submission and one cycle.
- **How the callback is protected:** the uploader sends no API key and no user. The path carries a random token, made
  at step 1 and stored on the file row; without it the answer is 404. This is the one endpoint with no read or write
  policy, and `EndpointConventionsTest` lists it by name. The callback path is a secret: the frontend passes it to the
  uploader and nowhere else.
- **A repeated callback changes nothing.**
- **A rejected file keeps the uploader's code** (`FILE_VIRUS`, `FILE_EMPTY`, `FILE_TOO_LARGE`, `FILE_INVALID_TYPE`,
  `FILE_UPLOAD_FAILED`), returned as `latestFile.rejectionCode`. A frontend shows its own text for the code, in
  English or Welsh. The uploader's own message is stored (`rejection_reason`) but never returned.
- **A stored file must be named `.csv`.** The frontend tells the uploader to accept every type a browser is known
  to send for a CSV file, which includes plain text and "no particular type". So the name is what says the file is
  meant as a CSV: one that isn't is recorded as rejected with `FILE_INVALID_TYPE`, as if the uploader had refused
  it. The uploader has already stored it; nothing reads it. Each file refused for its type, by the uploader or
  here, is logged with the type the browser declared and the type the uploader detected, so what producers'
  browsers really send can be counted.
- **A callback with no `file` in it is a rejected file, with no code.** That is an upload form whose file input
  isn't named `file`. It is answered 204 like any other: the uploader sends a callback again until it gets a 2xx.
- **A form sent with no file chosen never reaches this API.** The uploader marks the upload ready and sends no
  callback. The frontend finds out by asking the uploader's status, sends the user back to choose a file, and
  doesn't call step 4, so the row is still not sent and the next upload takes it.
- **Starting an upload again reuses the file row until a file is sent.** The frontend starts an upload each time it
  shows the upload page, before a file is chosen. While the newest row is not sent, step 1 returns that same
  `fileId` and `callbackPath` and adds no row; it records the user and time again. A new row is added once the
  newest file has been stored, rejected or failed.
- **Two files can be posted for one file row, and the first to report is kept.** Two upload pages can be open
  before either file is sent: a second tab, or another user of the organisation. Both have the same row and
  callback path, and both can post a file. The first report is recorded; the second finds the row no longer
  `Uploading` and changes nothing.
- **`uploadReference` says which upload was kept.** The frontend makes a reference for each upload and gives it to
  the uploader as `metadata.uploadReference`; the uploader sends it back with its report, and it is stored on the
  file row and returned as `latestFile.uploadReference`. A waiting page compares it with its own: if they differ,
  its file was not the one kept, and it tells the user to upload again. Null when no reference was given.
  `PackagingSubmissionEndpointsTest` pins this down
  (`Two_files_posted_for_one_file_row_keep_the_first_to_report_and_say_which_upload_it_was`).
- **Recording the callback and validating the file are two commands.** The first records what the uploader said, and a
  stored file becomes `Validating`. A background worker runs the second: see
  [Validating a file](#validating-a-file).
- The file name and its place in S3 arrive with the callback, not at step 1.
- The user who uploaded is recorded at step 1, because the callback has none.
- This API never calls the uploader. The frontend calls `/initiate`.
- This API reads S3 and never writes to it: to [validate a file](#validating-a-file), to give a producer the file
  they uploaded (`GET /packaging/submissions/{id}/files/{fileId}/content`), and to write a submitted file's rows.
  **It needs read access to the packaging files bucket:** without it every upload is rejected after a few tries.

To confirm with the CDP team before relying on it: that the callback can reach this service in each environment, and
that it sends no credentials.

## Validating a file

**Validation is asynchronous by design.** It is a step of its own, after the upload and apart from it, with its own
state. A file can be large and has to be read from S3, so nothing assumes validation finishes inside a request.

```
Uploading  --the uploader stored it-->   Validating  --validated-->  Valid | Invalid
Uploading  --the uploader rejected it--> Rejected
Validating --it can't be read-->         Rejected
```

- **Two commands, because they are two events:**
  - `RecordPackagingFileScanResult` is the uploader's callback. It records the file and sets `Validating`.
  - `ValidatePackagingFile` takes a file that is `Validating`, runs `IPackagingFileValidator`, and records the result:
    `Valid` or `Invalid`, with `error_count`, `warning_count` and `validated_at`. Nothing else sets those statuses.
- **A caller only ever waits.** While the file is `Uploading` or `Validating` the next step is `AwaitFileCheck`. The
  caller re-reads `GET /packaging/submissions/{id}` until the next step moves on, and doesn't need to know which of
  the two it is waiting for.
- **A background worker runs validation, not the callback.** The uploader waits for each callback's answer before it
  fetches more, and it is shared by every CDP service, so a slow answer holds up other services.
- **What is waiting is not queued anywhere else.** A file that is `Validating` is the work to do.
  `PackagingFileValidationWorker` looks every second (`Packaging:ValidationPollSeconds`) and runs
  `ValidatePackagingFile` for each. A restart loses nothing.
- **Several instances can run it.** The file's row is locked while it is validated, and the others pass over it. A
  failed try is counted under the same lock, so it can't overwrite a result another instance has just saved.
- **A file that can't be read** is tried 5 times (`validation_attempts`), logged each time, and then `Rejected` with
  the uploader's code `FILE_UPLOAD_FAILED`, so the user is told to upload it again. Files that have failed go behind
  those that haven't.
- **It is always on.** Without it no upload could finish. Every environment that takes uploads needs read access to
  the packaging files bucket, whether or not `Packaging:DataExtractionEnabled` is on.

### The whole file first

`PackagingFileValidator` reads the file from S3. It stops at the first of these that fails: the file then has that
one error, is `Invalid`, and its rows aren't checked.

| `latestFile.rejectionCode` | When |
|---|---|
| `80` | The first line isn't exactly the required columns, in order. So it also covers columns that are extra, renamed or in another order |
| `80` | The CSV can't be parsed: a quotation mark is out of place or never closed |
| `80` | A row has fewer values than there are columns, such as a line of spaces. More values than columns are ignored |
| `82` | There are no rows under the columns, or only blank lines |

- **The codes are EPR's**, from `ErrorCode` in epr-pom-func-submission-check-splitter, so a file fails here with the
  code it has in EPR. There is one exception: a row with no `organisation_id` (see [The rules](#the-rules)).
- **The code is in the same field and columns** (`rejection_code`, `rejection_reason`) as for a file the uploader
  rejected. The status tells the two apart. A frontend shows its own text for the code; the reason is stored and
  never returned. It is also recorded as an issue about the whole file: see
  [Errors and warnings](#errors-and-warnings).
- **A file that only has errors in its rows has no `rejectionCode`.** Its next step is `FixErrors` all the same.
- **The required columns are EPR's 15, in EPR's order** (`CsvDataRow` in the splitter). They are the columns of
  `pkg_packaging_data_row`.

### The rules

Then every row is checked against the rules. They are in `Application/Validation/`, ported one at a time from
`epr-pom-func-producer-validation`, with EPR's codes.

| Code | Rule | Type |
|---|---|---|
| `01` | `organisation_id` is exactly 6 digits | Error |
| `63` | A row with `packaging_type` `CW` doesn't have `packaging_material` `PC`, `GL`, `AL` or `ST` | Warning |

- **The values are read as text.** A rule says whether a value is right, such as a whole number, a code or the
  period, and reports the rows where it isn't.
- **A file that fails in EPR fails here.** A rule is EPR's rule, with these exceptions so far:
  - **Rule 01 is stricter than EPR's `ProducerIdValidator`,** which also takes `+12345` and a space with 5 digits.
    EPR fails those files earlier, because the id has to be the organisation's own reference number (its code 56).
    That check isn't here yet, so rule 01 stops them.
  - **A row with no `organisation_id` breaks rule 01,** including a row with no values in it, such as an empty
    spreadsheet row saved as a line of commas. In EPR that file fails as a whole with 82, "the file is empty",
    because its splitter can't group a row without an id. Here the user is told which rows to fix (SUB-454).
  - **Rule 63 matches the codes whatever their case,** so `cw` with `gl` warns. EPR's
    `PackagingTypePackagingMaterialValidator` matches them exactly.
  - **Rule 63 doesn't warn for a `CW` row with no `packaging_material`.** EPR's does. That is left out for now.
- **To port a rule about one row,** add a class in `Rules/` that implements `IPackagingRowRule`, and list it in
  `PackagingRules`. A warning is the same with `IssueType` `Warning`.
- **EPR's rules that look at several rows** (duplicates, one organisation size for the file) need a second kind of
  rule, run after the rows. Add it with the first one.
- **EPR's rules that are skipped when another has failed on the row** need to be told which have. Add that with the
  first one.
- `PackagingRowsValidator` is given a stream and returns what it found. It knows nothing of S3 or the database, so an
  endpoint that only validates could use it as it is.
- A row counts once for each rule it breaks.

### Errors and warnings

The counts recorded on the file row are all the workflow needs: the next step depends on them. Any error makes the
file `Invalid`, and the next step `FixErrors`.

What was found is in `pkg_submission_file_issue`: **one row for each rule the file broke**, not one for each row of
the file that broke it.

| Column | Holds |
|---|---|
| `code` | EPR's code for the rule. With the file's id, the key |
| `issue_type` | `Error` or `Warning` |
| `column_name` | The column the rule is about. Null when the issue is about the whole file |
| `issue_count` | How many times the rule was broken |
| `row_numbers` | Every row that broke it, in the file's order, as a Postgres `integer[]`. Empty when the issue is about the whole file |

- **Every row is recorded.** There is no limit, unlike EPR, which stops listing at 1,000 errors and 1,000 warnings.
  Only the row's number is kept, so a rule broken on every row of a very large file costs one number a row.
- **The counts on the file row are the sums of `issue_count`**: `error_count` over the `Error` rows and
  `warning_count` over the `Warning` rows. They are worked out from the issues (`PackagingFileCheck`) and saved in
  one transaction with them, so they can't differ.
- **An issue about the whole file** (codes 80 and 82) counts once and names no row: `issue_count` is 1 and
  `row_numbers` is empty. A check constraint allows nothing else: otherwise the list has `issue_count` rows.
- The value that was wrong isn't copied: it is in the file, at that row and column.
- To list a file's issues by row, walk the lists together: each is already in row order.
- Nothing returns the issues yet.

Every upload keeps its own file row and issues, so they are the record of what was checked, when, and the result.

## Writing the submitted file's rows

Submitting only changes the status. The file's rows are written to `pkg_packaging_data_row` afterwards, in the
background, because a file can be large.

- **What is waiting is not queued anywhere else.** A cycle with `submitted_at` set and `data_extracted_at` null is
  the work to do. `PackagingDataExtractionWorker` looks for the oldest every few seconds
  (`Packaging:DataExtractionPollSeconds`) and runs the `ExtractPackagingData` command for it. A restart loses
  nothing.
- **It is on unless an environment switches it off** (`Packaging:DataExtractionEnabled`). It needs the read access
  to the packaging files bucket that validation already needs. While it is off, submitted cycles wait.
- **One transaction per file.** The file is read from S3 as a stream and its rows are copied in; the rows and the
  cycle's `data_extracted_at` are committed together, so a file's rows are all there or none are. Running it again
  for the same file replaces them.
- **Several instances can run it.** The cycle's row is locked while its file is written, and the others pass over
  it.
- **One column per column of the POM file**, with the row's number. The organisation id (`integer`), the weight
  and the two unit counts (`bigint`) are whole numbers, as EPR's file rules require; the rest are the file's codes,
  as `text`. An empty value is null. Nothing else is checked: that belongs with validation.
- **A file that can't be read or written** is tried 5 times (`data_extract_attempts`), logged each time, and then
  left. That includes a file with something other than a whole number in a number column, such as `12.5` or
  `1,250`. The submission is unaffected. Today that can happen: validation reads the values as text, and the only
  row rule so far is for `organisation_id`.
- Nothing in the view or `NextStep()` depends on it: it is not a producer's step.

## Resubmission and the fee step

- A cycle is a **resubmission** when an earlier cycle was accepted. This is EPR's rule today. A cycle that follows a
  rejection is not a resubmission.
- Only a resubmission has a fee step. On a resubmission the next step after a valid file is `PayResubmissionFee`, and
  the cycle can't be submitted until that step is done.
- **The step is a placeholder.** `POST /packaging/submissions/{id}/resubmission-fee-payment` records a
  `paymentReference` on the cycle, and that is all. No fee is worked out and no payment is taken.
- **What fills it in:**
  - The fee is worked out by the Fees module (`IFeesApi`) from what the file says: the regulator, the members. It
    is not taken from the caller.
  - The payment is captured in the payment table ported from epr-payment-service. The cycle's `payment_reference` is
    the link to it.
  - See "Fees in a workflow" in [project_architecture.md](project_architecture.md) for the pattern.
- Fill this step in. Don't add a second one: where the fee sits in the workflow is already settled.

## What is a placeholder, and what is left out

| | Today | Where it goes when built |
|---|---|---|
| Validating the file | The whole-file checks, and one row rule: `organisation_id` | A class for each of EPR's other rules: see [The rules](#the-rules) |
| The errors and warnings themselves | Stored, not returned, except the code for a file that fails as a whole | An endpoint for the error screens |
| Telling anyone the rows are written, or couldn't be | Logged only | A team decision: a status for regulators, or an alert |
| The resubmission fee | Not worked out | `RecordPackagingResubmissionFeePayment`, through `IFeesApi`, from what the file says |
| The payment | A reference on the cycle | The payment table ported from epr-payment-service |
| The resubmission reference number (`PEPR…`) | Not there | A column on the cycle, set when the cycle opens |
| Is the period open for this submitter | Not checked | `StartPackagingFileUpload`, through `ISubmissionPeriodsApi` |
| Is the regulator the right nation | Not checked | `RecordPackagingRegulatorDecision` |
| Uploading while the regulator is deciding | Refused (409). EPR allows it | A team decision; `PackagingSubmission.StartFileUpload` |

**Deleting is not part of the workflow.** In test environments only, `DELETE /admin/packaging/submissions/{referenceNumber}`
removes a test organisation's submissions, with their files, cycles, issues and data rows, so a test can start with
none. A new table that refers to one of these has to be deleted there too (`DeleteOrganisationSubmissionsHandler`). See
"Deleting test submissions" in the README.

A first submission needs no switch to skip errors, warnings and payment: warnings don't block, and a
first submission has no fee step, so the next step after the upload is `SubmitToRegulator`.

## Adding a step

1. Say what the step records, and on which of the three things: the submission, a file or a cycle.
2. Add a method to `PackagingSubmission` that checks it is allowed, records it and returns a `Result`.
3. Add a `PackagingNextStep` value **only if the producer has to do something new**, and place it in `NextStep()`.
4. Add the command and handler (one folder under `Application/Commands/`), the request and the endpoint.
5. Add a changeset for any new column, and its mapping in `PackagingDbContext.cs`.
6. Add tests: in `ServiceTests/Packaging/PackagingSubmissionEndpointsTest.cs`.
7. Update this page.

## If the CSV file is replaced by screens

Nothing is built for this. The shape allows for it: a cycle submits a file today, and data entered on screens would be
another source of what a cycle submits. The submission, the cycle, the status and the next step don't depend on the
data being a file.
