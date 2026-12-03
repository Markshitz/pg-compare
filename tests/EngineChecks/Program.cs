using System.Globalization;
using Npgsql;
using PgCompare.Engine;

var failures = 0;
var HPort = int.Parse(Environment.GetEnvironmentVariable("HPORT") ?? "54330");
var ct = CancellationToken.None;
void Check(bool ok, string what) { Console.WriteLine((ok ? "  PASS " : "  FAIL ") + what); if (!ok) failures++; }
string Cs(string db) => $"Host=127.0.0.1;Port={HPort};Username=postgres;Database={db};Pooling=false";
async Task<string?> Scalar(string db, string sql)
{
    await using var c = new NpgsqlConnection(Cs(db));
    await c.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, c);
    var v = await cmd.ExecuteScalarAsync();
    return v is null or DBNull ? null : Convert.ToString(v, CultureInfo.InvariantCulture);
}
async Task Exec(string db, string sql)
{
    await using var c = new NpgsqlConnection(Cs(db));
    await c.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, c) { CommandTimeout = 0 };
    await cmd.ExecuteNonQueryAsync();
}
ConnectionProfile Profile(string db, string user = "postgres") => new() { Host = "127.0.0.1", Port = HPort, Database = db, Username = user, SslMode = SslModePreference.Disable };
async Task Clone()
{
    NpgsqlConnection.ClearAllPools();
    await Exec("postgres", "drop database if exists h_clone");
    await Exec("postgres", "create database h_clone template h_dst");
}
async Task Flow(string name, Func<Task> body)
{
    Console.WriteLine("== " + name);
    try { await body(); }
    catch (Exception ex) { Check(false, name + " threw " + ex.GetType().Name + ": " + ex.Message.Split('\n')[0]); }
}
string Short(string? s) => s is null ? "-" : s.Length <= 70 ? s : s[..70];

MigrationWorkspace? ws = null;
RepairPlan? plan = null;

await Flow("1. data compare: text key, keyless, wide rows (findings 1 and 2)", async () =>
{
    ws = new MigrationWorkspace();
    await ws.ConnectAsync(Profile("h_src"), Profile("h_dst"), ct);
    await ws.CompareSchemaAsync(new CompareScope { Schemas = ["app"] }, null, ct);
    await ws.CompareDataAsync(new DataCompareOptions { Mode = DataCompareMode.Exact, PreviewLimit = 20 }, null, ct);
    foreach (var t in ws.Data!.Tables)
        Console.WriteLine($"    {t.Table,-9} {t.Completeness,-8} match={t.Matching} missing={t.MissingOnDestination} changed={t.Changed} repair={t.RepairAllowed} err={Short(t.Error)}");
    var customer = ws.Data.Tables.Single(t => t.Table == "customer");
    Check(customer.Error is null && customer.Matching == 1 && customer.MissingOnDestination == 2 && customer.Changed == 1, "text-key table compares (match 1, missing 2, changed 1)");
    var keyless = ws.Data.Tables.Single(t => t.Table == "keyless");
    Check(keyless.Error is null && keyless.MissingOnDestination == 1, "keyless table compares (1 missing duplicate row)");
    var big = ws.Data.Tables.Single(t => t.Table == "big");
    Check(big.Error is null && big.Matching == 1 && big.Changed == 1, "wide-row table compares (1 match, 1 changed found by digest)");
});

await Flow("2. plan shape (findings 9, 10, 14)", async () =>
{
    ws!.BuildPlan(new RepairBuildOptions { OfferChangedRowUpdates = true });
    plan = ws.Plan!;
    foreach (var a in plan.Actions) Console.WriteLine($"    {a.Id,-40} {a.Kind,-18} supported={a.ApplySupported} deps=[{string.Join(",", a.DependsOn)}]");
    var ids = plan.Actions.Select(a => a.Id).ToList();
    Check(ids.Contains("constraint:app.t1.chk_positive") && ids.Contains("constraint:app.t2.chk_positive"), "same-named constraints get distinct action ids");
    Check(ids.Distinct().Count() == ids.Count, "all action ids are unique");
    Check(!ids.Any(i => i.Contains("app.v2")), "no actions for the missing view app.v2");
    var items = plan.Actions.FirstOrDefault(a => a.Id == "table:app.items");
    Check(items is { ApplySupported: false } && (items.BlockReason ?? "").Contains("sequence"), "CREATE TABLE with a serial default is blocked with a reason: " + Short(items?.BlockReason));
    var moody = plan.Actions.FirstOrDefault(a => a.Id == "table:app.moody");
    Check(moody is { ApplySupported: false } && (moody.BlockReason ?? "").Contains("enum"), "CREATE TABLE with a missing enum type is blocked with a reason: " + Short(moody?.BlockReason));
    RepairApplier_OrderDoesNotThrow(plan);
});

void RepairApplier_OrderDoesNotThrow(RepairPlan p)
{
    // Reports.SqlScript calls the same ordering Apply uses, so it throws on duplicate ids or cycles.
    var script = Reports.SqlScript(p, p.Actions.Where(a => a.ApplySupported && a.SelectedByDefault).Select(a => a.Id));
    Check(script.Length > 0, "ordering the selected actions does not throw");
}

await Flow("3. exported script: order, typed literals, runs on a copy (findings 3 and 4)", async () =>
{
    var ids = plan!.Actions.Where(a => a.ApplySupported && a.SelectedByDefault).Select(a => a.Id).ToList();
    var script = Reports.SqlScript(plan, ids);
    var firstA = script.IndexOf("INSERT INTO \"app\".\"a\"", StringComparison.Ordinal);
    var firstB = script.IndexOf("INSERT INTO \"app\".\"b\"", StringComparison.Ordinal);
    var constraint = script.IndexOf("ADD CONSTRAINT \"chk_positive\"", StringComparison.Ordinal);
    var lastInsert = script.LastIndexOf("INSERT INTO", StringComparison.Ordinal);
    Check(firstA >= 0 && firstB > firstA, "parent table rows are inserted before child table rows");
    Check(constraint > lastInsert, "constraints come after the inserts");
    Check(script.Contains("decode('ab', 'hex')"), "bytea is written as decode('..','hex')");
    Check(script.Contains("'3.75'") && !script.Contains("400e000000000000"), "float is written as a number, not as hex");
    Console.WriteLine("    " + string.Join("\n    ", script.Split('\n').Where(l => l.StartsWith("INSERT INTO \"app\".\"customer\"")).Select(Short)));
    await Clone();
    await Exec("h_clone", script);
    Check(await Scalar("h_clone", "select encode(data,'hex') from app.customer where id='k4'") == "ab", "script run on a copy: bytea stored as the real bytes (ab)");
    Check(await Scalar("h_clone", "select score from app.customer where id='k4'") == "3.75", "script run on a copy: float stored as 3.75");
    Check(await Scalar("h_clone", "select count(*) from app.b") == "2", "script run on a copy: child rows loaded without FK errors");
    var files = Reports.WriteReviewScripts(plan, ids).Files.Select(Path.GetFileName).Where(f => f!.EndsWith(".sql")).ToList();
    Console.WriteLine("    files: " + string.Join(", ", files));
    Check(files.Count >= 2 && files.Select(f => f![..2]).SequenceEqual(files.Select((_, i) => (i + 1).ToString("00"))), "review script files are numbered 01, 02, ... in run order");
});

await Flow("4. in-app apply: timestamp(3) key table, guarded update, stale-proof plan (findings 5, 7, 13, 15)", async () =>
{
    await Exec("h_dst", "update app.customer set name = 'CONCURRENT' where id = 'k2'");
    await Exec("h_src", "select nextval('app.cnt')");
    var ids = new[] { "insert:app.customer", "insert:app.a", "insert:app.b", "update:app.customer", "constraint:app.t1.chk_positive", "constraint:app.t2.chk_positive" };
    var wanted = plan!.Actions.Where(a => ids.Contains(a.Id)).Select(a => a.Id).ToList();
    Check(wanted.Count == ids.Length, "all six actions are in the plan");
    await ws!.ApplyAsync(new ApplyRequest { Approve = true, ConfirmationDatabase = "h_dst", ActionIds = wanted, IncludeChangedRowUpdates = true }, null, ct);
    var repair = ws.Repair!;
    foreach (var o in repair.Outcomes) Console.WriteLine($"    {o.ActionId,-34} {o.Status,-8} inserted={o.Inserted} updated={o.Updated} failed={o.Failed} stale={o.Stale} err={Short(o.Error)}");
    Console.WriteLine("    summary: " + Short(repair.Summary));
    Check(repair.Outcomes.All(o => o.Status == "applied") && !repair.Partial && repair.Summary.StartsWith("Selected fixes finished"), "everything applied, summary is clean");
    Check(await Scalar("h_dst", "select count(*) from app.customer") == "4", "customer rows inserted (the timestamp(3) column no longer blocks Apply)");
    Check(await Scalar("h_dst", "select name || '/' || status from app.customer where id = 'k2'") == "CONCURRENT/vip", "update wrote status and did not overwrite the concurrent edit to name");
    Check(await Scalar("h_dst", "select count(*) from pg_constraint where conname = 'chk_positive'") == "2", "both same-named constraints created");
});

await Flow("5. missing schema and extension verdict (findings 8 and 11)", async () =>
{
    var w = new MigrationWorkspace();
    await w.ConnectAsync(Profile("h_src"), Profile("h_dst"), ct);
    await w.CompareSchemaAsync(new CompareScope { Schemas = ["lost"] }, null, ct);
    var schemaFinding = w.Schema!.Findings.FirstOrDefault(f => f.ObjectType == "schema" && f.Name == "lost");
    Check(schemaFinding?.Kind == FindingKind.MissingOnDestination, "schema missing on the destination is reported as missing (was: Matching)");
    w.BuildPlan(new RepairBuildOptions());
    var create = w.Plan!.Actions.FirstOrDefault(a => a.Id == "schema:lost");
    var table = w.Plan.Actions.FirstOrDefault(a => a.Id == "table:lost.tbl");
    Check(create is { ApplySupported: true } && table is not null && table.DependsOn.Contains("schema:lost"), "plan creates the schema first, and the table depends on it");
    var e = new MigrationWorkspace();
    await e.ConnectAsync(Profile("h_src"), Profile("h_dst"), ct);
    await e.CompareSchemaAsync(new CompareScope { Schemas = ["public"] }, null, ct);
    var unsupported = e.Schema!.Findings.Count(f => f.Kind == FindingKind.Unsupported);
    var rest = e.Schema.Findings.Where(f => f.Kind != FindingKind.Matching).ToList();
    Console.WriteLine($"    public: findings={e.Schema.Findings.Count} unsupported={unsupported} fullyMatched={e.Schema.FullyMatched}; not matching: " + string.Join(", ", rest.Select(f => f.ObjectType + " " + f.Name + " " + f.Kind)));
    Check(unsupported == 0 && rest.All(f => f.Name == "victim" || f.Parent == "victim"), "pgcrypto in both databases: no Unsupported findings; the only difference left is my own test table public.victim");
});

await Flow("6. cancel in the middle of Apply keeps the report (finding 12)", async () =>
{
    var w = new MigrationWorkspace();
    await w.ConnectAsync(Profile("h_src"), Profile("h_dst"), ct);
    await w.CompareSchemaAsync(new CompareScope { Schemas = ["canc"] }, null, ct);
    w.BuildPlan(new RepairBuildOptions());
    var ids = w.Plan!.Actions.Select(a => a.Id).ToList();
    Console.WriteLine("    actions: " + string.Join(", ", ids));
    using var cts = new CancellationTokenSource();
    var progress = new Hook(r => { if (r.Detail == "Create table canc.y") cts.Cancel(); });
    await w.ApplyAsync(new ApplyRequest { Approve = true, ConfirmationDatabase = "h_dst", ActionIds = ids }, progress, cts.Token);
    var repair = w.Repair;
    Check(repair is not null, "ApplyAsync returned a report instead of throwing");
    if (repair is null) return;
    foreach (var o in repair.Outcomes) Console.WriteLine($"    {o.ActionId,-20} {o.Status}");
    Check(repair.Partial && repair.Summary.StartsWith("Repair was cancelled"), "report is marked partial and says it was cancelled");
    Check(repair.Outcomes.Any(o => o.Status == "applied") && repair.Outcomes.Any(o => o.Status == "cancelled"), "report lists what was committed and what was cancelled");
    Check(await Scalar("h_dst", "select to_regclass('canc.x') is not null and to_regclass('canc.y') is null") == "True", "database holds the committed table x and not the cancelled table y");
});

await Flow("7. object name with a line break cannot inject SQL (finding 6)", async () =>
{
    var w = new MigrationWorkspace();
    await w.ConnectAsync(Profile("h_src"), Profile("h_dst"), ct);
    await w.CompareSchemaAsync(new CompareScope { Schemas = ["inj"] }, null, ct);
    w.BuildPlan(new RepairBuildOptions());
    var ids = w.Plan!.Actions.Where(a => a.ApplySupported).Select(a => a.Id).ToList();
    var script = Reports.SqlScript(w.Plan, ids);
    Check(script.Contains("-- Create table inj.evil DROP TABLE victim; --"), "the comment line holds the whole object name on one line");
    await Clone();
    await Exec("h_clone", script);
    Check(await Scalar("h_clone", "select to_regclass('public.victim') is not null") == "True", "script run on a copy: the victim table survives");
    var review = Reports.WriteReviewScripts(w.Plan, ids);
    var all = string.Join("\n", review.Files.Where(f => f.EndsWith(".sql")).Select(File.ReadAllText));
    Check(all.Contains("-- Create table inj.evil DROP TABLE victim; --"), "review script files keep the object name on one comment line too");
});


await Flow("8. Apply into tables with enum, numeric(38,18), array, json, timestamptz(3), timetz columns and a float key", async () =>
{
    var w = new MigrationWorkspace();
    await w.ConnectAsync(Profile("h_src"), Profile("h_dst"), ct);
    await w.CompareSchemaAsync(new CompareScope { Schemas = ["enm"] }, null, ct);
    await w.CompareDataAsync(new DataCompareOptions { Mode = DataCompareMode.Exact }, null, ct);
    w.BuildPlan(new RepairBuildOptions());
    var ids = w.Plan!.Actions.Where(a => a.Kind == RepairKind.InsertMissingRows && a.ApplySupported).Select(a => a.Id).ToList();
    Console.WriteLine("    inserts: " + string.Join(", ", ids));
    await w.ApplyAsync(new ApplyRequest { Approve = true, ConfirmationDatabase = "h_dst", ActionIds = ids }, null, ct);
    foreach (var o in w.Repair!.Outcomes) Console.WriteLine($"    {o.ActionId} {o.Status} inserted={o.Inserted} failed={o.Failed} notes={Short(string.Join(" | ", o.Notes))} err={Short(o.Error)}");
    Check(w.Repair.Outcomes.Count == 2 && w.Repair.Outcomes.All(o => o.Status == "applied"), "both inserts applied (enm.t and the float-key table enm.f)");
    var row = "select m::text||'|'||n::text||'|'||arr::text||'|'||j::text||'|'||ts::text||'|'||tz::text||'|'||big::text||'|'||ta::text from enm.t order by id";
    var fromSource = await Scalar("h_src", row); var fromDestination = await Scalar("h_dst", row);
    Console.WriteLine("    destination row: " + fromDestination);
    Check(fromSource is not null && fromSource == fromDestination, "destination row is identical to the source row (numeric(38,18), timetz, arrays with commas and quotes, enum, json)");
    Check(await Scalar("h_dst", "select string_agg(id::text, ',' order by id) from enm.f") == "1.5,2.25", "float-key row 2.25 inserted");
});

await Flow("9. text keys outside the BMP sort like the server (UTF-8 order, not UTF-16)", async () =>
{
    var w = new MigrationWorkspace();
    await w.ConnectAsync(Profile("h_src"), Profile("h_dst"), ct);
    await w.CompareSchemaAsync(new CompareScope { Schemas = ["uni"] }, null, ct);
    await w.CompareDataAsync(new DataCompareOptions { Mode = DataCompareMode.Exact }, null, ct);
    var t = w.Data!.Tables.Single(x => x.Table == "t");
    Console.WriteLine($"    match={t.Matching} missing={t.MissingOnDestination} destOnly={t.DestinationOnly} err={Short(t.Error)}");
    Check(t.Error is null && t.Matching == 2 && t.MissingOnDestination == 1 && t.DestinationOnly == 0, "U+FF5E and U+1F600 keys pair up correctly (2 match, 1 missing, 0 destination-only)");
});

await Flow("10. sequence advance: quoted name, fresh sequence left alone (finding setval)", async () =>
{
    var w = new MigrationWorkspace();
    await w.ConnectAsync(Profile("h_src"), Profile("h_dst"), ct);
    await w.CompareSchemaAsync(new CompareScope { Schemas = ["seq"] }, null, ct);
    w.BuildPlan(new RepairBuildOptions { OfferSequenceAdvances = true });
    var ids = w.Plan!.Actions.Where(a => a.Kind == RepairKind.AdvanceSequence).Select(a => a.Id).ToList();
    Console.WriteLine("    " + string.Join(", ", ids));
    Check(ids.Count == 2, "two sequence actions are planned");
    await w.ApplyAsync(new ApplyRequest { Approve = true, ConfirmationDatabase = "h_dst", ActionIds = ids, IncludeSequenceAdvances = true }, null, ct);
    Check(w.Repair!.Outcomes.All(o => o.Status == "applied"), "both sequence actions applied (mixed-case sequence name works)");
    Check(await Scalar("h_dst", "select nextval('seq.\"MySeq\"')") == "6", "sequence with rows 1..5 continues at 6");
    Check(await Scalar("h_dst", "select nextval('seq.e_id_seq')") == "1", "sequence of an empty table still starts at 1");
});

await Flow("11. a foreign key waits for the key it references, whatever the names sort like", async () =>
{
    var w = new MigrationWorkspace();
    await w.ConnectAsync(Profile("h_src"), Profile("h_dst"), ct);
    await w.CompareSchemaAsync(new CompareScope { Schemas = ["fk"] }, null, ct);
    w.BuildPlan(new RepairBuildOptions());
    var fkAction = w.Plan!.Actions.Single(a => a.Id == "constraint:fk.child2.aaa_fk");
    Check(fkAction.DependsOn.Contains("constraint:fk.parent2.zzz_pk"), "the foreign key depends on the primary key action");
    await w.ApplyAsync(new ApplyRequest { Approve = true, ConfirmationDatabase = "h_dst", ActionIds = w.Plan.Actions.Select(a => a.Id).ToList() }, null, ct);
    Check(w.Repair!.Outcomes.Count == 2 && w.Repair.Outcomes.All(o => o.Status == "applied"), "primary key and foreign key both applied, in the right order");
});

await Flow("12. a unique index that a foreign key points at is still compared", async () =>
{
    var w = new MigrationWorkspace();
    await w.ConnectAsync(Profile("h_src"), Profile("h_dst"), ct);
    await w.CompareSchemaAsync(new CompareScope { Schemas = ["idx"] }, null, ct);
    var f = w.Schema!.Findings.FirstOrDefault(x => x.ObjectType == "index" && x.Name == "p_a_uq");
    Check(f?.Kind == FindingKind.MissingOnDestination, "missing unique index p_a_uq is reported (was hidden because a foreign key references it)");
    w.BuildPlan(new RepairBuildOptions());
    await w.ApplyAsync(new ApplyRequest { Approve = true, ConfirmationDatabase = "h_dst", ActionIds = w.Plan!.Actions.Select(a => a.Id).ToList() }, null, ct);
    Check(w.Repair!.Outcomes.All(o => o.Status == "applied") && await Scalar("h_dst", "select to_regclass('idx.p_a_uq') is not null") == "True", "index created, then the foreign key that needs it");
});

await Flow("13. a role that may not call pg_control_system() can still connect; repair is blocked", async () =>
{
    var w = new MigrationWorkspace();
    await w.ConnectAsync(Profile("h_src", "lowpriv"), Profile("h_dst", "lowpriv"), ct);
    Check(w.SameDatabaseDecision == SameDatabaseDecision.Unknown, "decision is Unknown, not a crash");
    await w.CompareSchemaAsync(new CompareScope { Schemas = ["app"] }, null, ct);
    Check(w.SourceInventory!.Failures.Count == 0 && w.Schema!.Findings.Count > 0, "catalog reads work (no 'current transaction is aborted' cascade)");
});

await Flow("14. Quick mode with fingerprints survives; views do not block a full match; empty selection is refused", async () =>
{
    var q = new MigrationWorkspace();
    await q.ConnectAsync(Profile("h_src"), Profile("h_dst"), ct);
    await q.CompareSchemaAsync(new CompareScope { Schemas = ["app"] }, null, ct);
    await q.CompareDataAsync(new DataCompareOptions { Mode = DataCompareMode.Quick, QuickFingerprints = true }, null, ct);
    var c = q.Data!.Tables.Single(x => x.Table == "customer");
    Console.WriteLine($"    customer: completeness={c.Completeness} mismatchedChunks={c.FingerprintMismatchedChunks} notes={Short(string.Join(" | ", c.Notes))}");
    Check(c.FingerprintMismatchedChunks is not null, "fingerprints ran for a text-key table (they used to fail on the sort clause)");
    var v = new MigrationWorkspace();
    await v.ConnectAsync(Profile("h_src"), Profile("h_dst"), ct);
    await v.CompareSchemaAsync(new CompareScope { Schemas = ["vw"] }, null, ct);
    await v.CompareDataAsync(new DataCompareOptions { Mode = DataCompareMode.Exact }, null, ct);
    Check(v.Data!.FullyMatched, "schema with a table and a view, same rows: data is fully matched");
    var e = new MigrationWorkspace();
    await e.ConnectAsync(Profile("h_src"), Profile("h_dst"), ct);
    var refused = false;
    try { await e.CompareSchemaAsync(new CompareScope { Schemas = [] }, null, ct); } catch (InvalidOperationException) { refused = true; }
    Check(refused, "comparing with no schema selected is refused");
});

await Flow("15. CSV export neutralises formulas but keeps numbers", async () =>
{
    var table = new TableDataResult { Schema = "s", MappedSchema = "s", Table = "t", Preview = [new RowPreview { Kind = "missing", Key = "id=1", Columns = [new ColumnDiff { Column = "c", Source = "=HYPERLINK(\"http://x\")", Destination = "-5" }] }] };
    var csv = Reports.Csv(new DataCompareResult { Tables = [table] });
    Check(csv.Contains("'=HYPERLINK") && csv.Contains(",-5"), "formula cell gets a leading apostrophe, -5 stays a number");
    await Task.CompletedTask;
});

await Flow("16. PostgreSQL 18 virtual generated columns: rows insert, tables are created (PostgreSQL 18 only)", async () =>
{
    var version = int.Parse((await Scalar("h_src", "select current_setting('server_version_num')"))!);
    if (version < 180000) { Console.WriteLine("  SKIP needs PostgreSQL 18 (this is " + version + ")"); return; }
    var w = new MigrationWorkspace();
    await w.ConnectAsync(Profile("h_src"), Profile("h_dst"), ct);
    await w.CompareSchemaAsync(new CompareScope { Schemas = ["v18"] }, null, ct);
    await w.CompareDataAsync(new DataCompareOptions { Mode = DataCompareMode.Exact }, null, ct);
    w.BuildPlan(new RepairBuildOptions());
    var ids = w.Plan!.Actions.Where(a => a.ApplySupported).Select(a => a.Id).ToList();
    Console.WriteLine("    " + string.Join(", ", ids));
    await w.ApplyAsync(new ApplyRequest { Approve = true, ConfirmationDatabase = "h_dst", ActionIds = ids }, null, ct);
    foreach (var o in w.Repair!.Outcomes) Console.WriteLine($"    {o.ActionId} {o.Status} inserted={o.Inserted} err={Short(o.Error)} notes={Short(string.Join(" | ", o.Notes))}");
    Check(w.Repair.Outcomes.Count == 2 && w.Repair.Outcomes.All(o => o.Status == "applied"), "insert into v18.t and CREATE TABLE v18.m both applied");
    Check(await Scalar("h_dst", "select id || ',' || a || ',' || v from v18.t") == "1,5,10", "row stored; the virtual column is computed by the server (1,5,10)");
    Check(await Scalar("h_dst", "select attgenerated::text from pg_attribute where attrelid = 'v18.m'::regclass and attname = 'v'") == "v", "created table keeps the column as VIRTUAL");
});

Console.WriteLine(failures == 0 ? "\nALL CHECKS PASSED" : $"\n{failures} CHECK(S) FAILED");
return failures == 0 ? 0 : 1;

sealed class Hook(Action<EngineProgress> onReport) : IProgress<EngineProgress>
{
    public void Report(EngineProgress value) => onReport(value);
}
