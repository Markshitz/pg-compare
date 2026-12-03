# Engine checks

End-to-end checks that drive the real comparison engine against a live PostgreSQL server: text keys, wide rows,
exported scripts, Apply, cancel, extensions, roles, sequences and more. Every check prints PASS or FAIL.

You need a PostgreSQL server (any version from 14 to 18) where you are a superuser, the `psql` client and the .NET 10 SDK.
The checks create and drop the databases `h_src`, `h_dst` and `h_clone` and the role `lowpriv`, so never point them at a server you care about.

```bash
export HPORT=5432            # port of the test server
export PGHOST=127.0.0.1 PGUSER=postgres
tests/EngineChecks/reset.sh
dotnet run --project tests/EngineChecks -c Release
```

The GitHub Actions workflow `.github/workflows/engine-checks.yml` runs this against PostgreSQL 14, 15, 16, 17 and 18.
