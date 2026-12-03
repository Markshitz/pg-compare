# pg-compare
Compare two PostgreSQL databases schema and data, and get dependency-ordered fix scripts. Windows, runs locally.



# PG Compare

Compare two PostgreSQL databases (schema and data) and get SQL fix scripts you can review and run.

## What it checks
- Schema: tables, columns, constraints (including foreign keys), indexes, sequences, views, functions, triggers, row-level-security policies, enums and extensions, plus table owners and privileges. Objects that belong to an extension are not listed; extensions are compared by name and version.
- Data: missing and changed rows, NULL-safe (IS DISTINCT FROM). Rows are read from both servers in key order and merged, so memory stays small. Text, json, bytea and array values larger than 64 KiB are compared by SHA-256 digest, which keeps very wide rows under PostgreSQL's 1 GB limit (error 54000).
- Quick mode compares row counts and optional chunk fingerprints. It can show that tables differ, never that they are equal.

## Fix scripts
- Numbered SQL files, one per kind of change (schemas, tables, columns, rows, indexes, constraints, ...), in the order they must run
- Changed rows are only included when you opt in, and go in their own file so you can check them first
- The scripts are not idempotent: running one twice fails on objects that already exist
- You review and run the scripts yourself. PG Compare can also apply selected fixes for you; see Security.

## Security
- Connects only to the two servers you enter (it also opens the `postgres` or `template1` database on each to list the databases). No telemetry, no other network calls.
- Listens on 127.0.0.1 only and answers only requests addressed to 127.0.0.1 or localhost.
- Never writes to the source database.
- Writes to the destination only when you click Apply and type the destination database name. It never deletes destination rows and never drops objects.
- The row values it compares are written to temporary files on this PC (comparison data and exported scripts). Delete them when you are done.

## Quick start
1. Download `PgCompare-v5.3.exe` from Releases (Windows x64, self-contained, no .NET install needed)
2. Verify: `certutil -hashfile PgCompare-v5.3.exe SHA256`
Expected: `2a84900952ec55ffcaab26c477e14ed9a1af1a7bd79580220631e4d6b6fad484`
3. Run it. It prints the address to open in your browser (localhost).
4. Enter source and target connections, click Compare, review the report, download the scripts.

Windows may show a SmartScreen warning because this beta is unsigned. Click "More info", then "Run anyway".

## Before running fix scripts
Scripts change the target database. Review every script, take a backup, and test on a copy first. Use at your own risk.

## Limits
- Partitioned tables, foreign tables and the contents of materialized views are not compared row by row.
- A column of a type that cannot be compared exactly is listed as excluded, and its table is never reported as fully matched.
- Row-level security can hide rows from the role you connect with. Counts then cover only the rows that role can see.
- Repair never creates sequences or types. It stops with a reason when a missing table needs a sequence or an enum that the destination lacks.

## Status
Free beta. Supports PostgreSQL 14 through 18. The automated engine checks in `tests/EngineChecks` run on PostgreSQL 14, 15, 16, 17 and 18 in GitHub Actions on every push.

## Changelog
- 5.3: Fixed text-key and keyless tables failing to compare, Apply refusing tables with `timestamp(3)` or enum columns, and exported scripts that corrupted `bytea` values or ran out of order. A missing destination schema is now reported, extension-owned objects are ignored, a cancelled Apply keeps its report, and the local server only answers requests for 127.0.0.1 or localhost.
- 5.2: Fixed "out of memory" (PostgreSQL error 54000) when comparing tables with wide rows.

## Feedback
Open an Issue or message me on LinkedIn. Bugs, wrong diffs and missing objects are all welcome.

## License
All rights reserved. Free to use during the beta.
