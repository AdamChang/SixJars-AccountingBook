using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Images;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using SixJars.Domain.Common;
using SixJars.Domain.Tests;
using SixJars.Infrastructure.Persistence;
using SixJars.Tests.Shared;
using Testcontainers.PostgreSql;
using Xunit;

namespace SixJars.Infrastructure.Tests.Backup;

/// <summary>
/// 資料庫備份 Job（<c>infra/backup</c>，ADR 0017）：建置真正的 image，對 PostgreSQL 18（與正式環境同版）匯出，
/// 上傳到假的 GCS，再把收到的檔案還原到空的資料庫比對。
/// </summary>
public class DatabaseBackupJobTests(DatabaseBackupJobTests.Fixture fixture) : IClassFixture<DatabaseBackupJobTests.Fixture>
{
    private const string AppPassword = "p4ss+w0rd/with=symbols==";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Uploaded_backup_restores_to_identical_data()
    {
        await using var gcs = await FakeGcs.StartAsync();

        var run = await fixture.RunJobAsync(gcs);

        run.ExitCode.Should().Be(0, run.Logs);
        var recent = gcs.Objects.Keys.Should().ContainSingle(k => Regex.IsMatch(k, @"^recent/sixjars-\d{8}-\d{6}\.dump$")).Subject;
        var month = $"{recent[15..19]}-{recent[19..21]}";
        gcs.Objects.Keys.Should().BeEquivalentTo([recent, $"monthly/sixjars-{month}.dump"]);
        gcs.Objects[$"monthly/sixjars-{month}.dump"].Should().Equal(gcs.Objects[recent]);

        var restored = await fixture.RestoreAsync(gcs.Objects[recent]);
        var source = await Fixture.FingerprintAsync(fixture.SourceConnectionString);
        source.Should().ContainKeys("Books", "Postings", "BookCreators", "McpGrants", "DataProtectionKeys", "__EFMigrationsHistory");
        source["Postings"].Should().NotStartWith("0:", "測試資料必須真的有分錄");
        (await Fixture.FingerprintAsync(restored)).Should().BeEquivalentTo(source);

        // 別家廠商不一定能建立 Neon 預裝的 extension，備份裡不可以有。
        (await Fixture.ExtensionsAsync(restored)).Should().Equal("plpgsql");

        // 還原後的資料庫能直接交給 app 使用：沒有未套用的 migration，identity 也接得下去。
        await using var db = Fixture.CreateDbContext(restored);
        (await db.Database.GetPendingMigrationsAsync(Ct)).Should().BeEmpty();
        var insertKey = async () => await db.Database.ExecuteSqlRawAsync(
            """INSERT INTO "DataProtectionKeys" ("FriendlyName", "Xml") VALUES ('after-restore', '<key/>')""", Ct);
        await insertKey.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Existing_monthly_backup_is_kept()
    {
        await using var gcs = await FakeGcs.StartAsync();
        (await fixture.RunJobAsync(gcs)).ExitCode.Should().Be(0);
        var monthly = gcs.Objects.Keys.Single(k => k.StartsWith("monthly/", StringComparison.Ordinal));
        byte[] original = [1, 2, 3];
        // 只留當月的那一份：清掉 recent，兩次執行落在同一秒時才不會撞名。
        gcs.Objects.Clear();
        gcs.Objects[monthly] = original;

        var second = await fixture.RunJobAsync(gcs);

        second.ExitCode.Should().Be(0, second.Logs);
        gcs.Objects.Keys.Should().ContainSingle(k => k.StartsWith("recent/", StringComparison.Ordinal));
        gcs.Objects[monthly].Should().Equal(original);
    }

    [Fact]
    public async Task Rejected_upload_fails_the_job()
    {
        await using var gcs = await FakeGcs.StartAsync();
        gcs.RejectUploads = true;

        var run = await fixture.RunJobAsync(gcs);

        run.ShouldHaveFailedWith("HTTP 403");
    }

    [Fact]
    public async Task Wrong_password_fails_without_leaking_it()
    {
        await using var gcs = await FakeGcs.StartAsync();

        var run = await fixture.RunJobAsync(gcs, c => c.Password = "wrong-secret-value");

        run.ShouldHaveFailedWith("讀取資料表清單");
        run.Logs.Should().NotContain("wrong-secret-value");
        gcs.Objects.Should().BeEmpty();
    }

    [Fact]
    public async Task Empty_database_fails_instead_of_producing_an_empty_backup()
    {
        await using var gcs = await FakeGcs.StartAsync();

        var run = await fixture.RunJobAsync(gcs, c => c.Database = "postgres");

        run.ShouldHaveFailedWith("沒有任何資料表");
        gcs.Objects.Should().BeEmpty();
    }

    [Fact]
    public async Task Unreadable_table_fails_the_job()
    {
        await using var gcs = await FakeGcs.StartAsync();
        await fixture.ExecuteAsync("""REVOKE SELECT ON "Postings" FROM sixjars_app""");
        try
        {
            var run = await fixture.RunJobAsync(gcs);

            run.ShouldHaveFailedWith("pg_dump");
            gcs.Objects.Should().BeEmpty();
        }
        finally
        {
            await fixture.ExecuteAsync("""GRANT SELECT ON "Postings" TO sixjars_app""");
        }
    }

    public sealed record JobRun(long ExitCode, string Logs)
    {
        /// <summary>失敗必須同時有非 0 的結束碼與一行結構化的 ERROR log：告警靠後者。</summary>
        public void ShouldHaveFailedWith(string reason)
        {
            ExitCode.Should().NotBe(0, Logs);
            var error = Logs.Split('\n').Should().ContainSingle(l => l.Contains("db_backup_failed")).Subject;
            var entry = JsonDocument.Parse(error).RootElement;
            entry.GetProperty("severity").GetString().Should().Be("ERROR");
            entry.GetProperty("message").GetString().Should().Contain(reason);
            Logs.Should().NotContain(AppPassword).And.NotContain(FakeGcs.Token);
        }
    }

    public sealed class Fixture : IAsyncLifetime
    {
        private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:18-alpine").Build();

        private readonly IFutureDockerImage _image = new ImageFromDockerfileBuilder()
            .WithDockerfileDirectory(Path.Combine(RepoPaths.Root, "infra", "backup"))
            .WithCleanUp(true)
            .Build();

        /// <summary>擁有者（superuser）的連線字串；Job 用的是只有 DML 權限的 sixjars_app。</summary>
        public string SourceConnectionString { get; private set; } = "";

        public async ValueTask InitializeAsync()
        {
            await Task.WhenAll(_postgres.StartAsync(Ct), _image.CreateAsync(Ct));
            SourceConnectionString = ConnectionString("source");

            await using (var db = CreateDbContext(SourceConnectionString))
            {
                await db.Database.MigrateAsync(Ct);
                var sample = new SampleBook();
                db.Books.Add(sample.Book);
                db.Transactions.AddRange(
                    sample.Factory.Income(new DateOnly(2026, 1, 30), sample.Bank.Id, sample.Salary.Id, 84223m, budgetMonth: new BudgetMonth(2026, 2)),
                    sample.Factory.LoanPayment(new DateOnly(2026, 1, 9), sample.Bank.Id, sample.Loan.Id, 32503m, 28085m, sample.LoanExpense.Id,
                        "引號 ' 與 \\ 反斜線\n換行 🍚"));
                await db.SaveChangesAsync(Ct);
            }

            // 角色與授權照 docs/deploy.md §3.3；Neon 另外預先裝了 pg_stat_statements。
            await ExecuteAsync(
                $"""
                INSERT INTO "DataProtectionKeys" ("FriendlyName", "Xml") VALUES ('key', '<key/>');
                CREATE EXTENSION pg_stat_statements;
                CREATE ROLE sixjars_app WITH LOGIN PASSWORD '{AppPassword}';
                GRANT USAGE ON SCHEMA public TO sixjars_app;
                GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO sixjars_app;
                GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA public TO sixjars_app;
                REVOKE UPDATE, DELETE ON "AuditEntries" FROM sixjars_app;
                REVOKE INSERT, UPDATE, DELETE ON "__EFMigrationsHistory" FROM sixjars_app;
                """);
        }

        public async ValueTask DisposeAsync()
        {
            await _postgres.DisposeAsync();
            await _image.DisposeAsync();
        }

        public static SixJarsDbContext CreateDbContext(string connectionString) =>
            new(new DbContextOptionsBuilder<SixJarsDbContext>()
                .UseNpgsql(SixJarsConnectionString.ForNpgsql(connectionString)).Options);

        public async Task ExecuteAsync(string sql)
        {
            await using var dataSource = NpgsqlDataSource.Create(SourceConnectionString);
            await using var command = dataSource.CreateCommand(sql);
            await command.ExecuteNonQueryAsync(Ct);
        }

        internal async Task<JobRun> RunJobAsync(FakeGcs gcs, Action<NpgsqlConnectionStringBuilder>? change = null)
        {
            var connection = new NpgsqlConnectionStringBuilder
            {
                Host = _postgres.IpAddress,
                Port = 5432,
                Database = "source",
                Username = "sixjars_app",
                Password = AppPassword,
                SslMode = SslMode.Disable,
            };
            change?.Invoke(connection);
            // 正式環境的 secret 是手寫的格式；NpgsqlConnectionStringBuilder 會替含 = 的值加引號，所以自己組。
            var secret = $"Host={connection.Host};Port={connection.Port};Database={connection.Database};" +
                $"Username={connection.Username};Password={connection.Password};SSL Mode={connection.SslMode}\n";

            await using var job = new ContainerBuilder(_image)
                .WithEnvironment("BACKUP_BUCKET", FakeGcs.Bucket)
                .WithEnvironment("GCS_ENDPOINT", gcs.ContainerUrl)
                .WithEnvironment("METADATA_ENDPOINT", gcs.ContainerUrl)
                .WithResourceMapping(System.Text.Encoding.UTF8.GetBytes(secret), "/secrets/sixjars-db/value")
                .Build();
            try
            {
                await job.StartAsync(Ct);
            }
            catch (ContainerNotRunningException)
            {
                // Job 跑完就結束；比啟動檢查更快結束時，Testcontainers 會當成啟動失敗。結果由下面的結束碼判斷。
            }

            var exitCode = await job.GetExitCodeAsync(Ct);
            var (stdout, stderr) = await job.GetLogsAsync(timestampsEnabled: false, ct: Ct);
            return new JobRun(exitCode, stdout + stderr);
        }

        /// <summary>照 docs/deploy.md §11 的方式還原到新的空資料庫，回傳它的連線字串。</summary>
        public async Task<string> RestoreAsync(byte[] dump)
        {
            var database = $"restored_{Guid.NewGuid():N}";
            var file = $"/tmp/{database}.dump";
            await _postgres.CopyAsync(dump, file, ct: Ct);
            await ExecInPostgresAsync("createdb", "-U", PostgreSqlBuilder.DefaultUsername, database);
            await ExecInPostgresAsync("pg_restore", "-U", PostgreSqlBuilder.DefaultUsername, "--exit-on-error",
                "--no-owner", "--no-privileges", "--dbname", database, file);
            return ConnectionString(database);
        }

        /// <summary>每張表的「筆數:內容雜湊」，加上每個 sequence 的目前值。</summary>
        public static async Task<Dictionary<string, string>> FingerprintAsync(string connectionString)
        {
            await using var dataSource = NpgsqlDataSource.Create(connectionString);
            var queries = new List<(string Name, string Sql)>();
            await using (var command = dataSource.CreateCommand(
                """
                SELECT tablename, format('SELECT count(*) || '':'' || coalesce(md5(string_agg(t::text, ''|'' ORDER BY t::text)), '''') FROM %I t', tablename)
                  FROM pg_tables WHERE schemaname = 'public'
                UNION ALL
                SELECT sequencename, format('SELECT last_value::text FROM %I', sequencename) FROM pg_sequences WHERE schemaname = 'public'
                """))
            await using (var reader = await command.ExecuteReaderAsync(Ct))
            {
                while (await reader.ReadAsync(Ct))
                {
                    queries.Add((reader.GetString(0), reader.GetString(1)));
                }
            }

            var result = new Dictionary<string, string>();
            foreach (var (name, sql) in queries)
            {
                await using var command = dataSource.CreateCommand(sql);
                result[name] = (string)(await command.ExecuteScalarAsync(Ct))!;
            }

            return result;
        }

        public static async Task<List<string>> ExtensionsAsync(string connectionString)
        {
            await using var db = CreateDbContext(connectionString);
            return await db.Database.SqlQueryRaw<string>("SELECT extname::text FROM pg_extension").ToListAsync(Ct);
        }

        private string ConnectionString(string database) =>
            new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString()) { Database = database, Pooling = false }.ConnectionString;

        private async Task ExecInPostgresAsync(params string[] command)
        {
            var result = await _postgres.ExecAsync(command, Ct);
            result.ExitCode.Should().Be(0, result.Stderr);
        }
    }

    /// <summary>GCS 與 metadata server 的替身：只接受備份腳本應該送出的請求，其他一律拒絕。</summary>
    internal sealed class FakeGcs : IAsyncDisposable
    {
        public const string Bucket = "test-bucket";
        public const string Token = "fake-access-token";

        private readonly WebApplication _app;

        private FakeGcs(WebApplication app) => _app = app;

        public ConcurrentDictionary<string, byte[]> Objects { get; } = new();
        public bool RejectUploads { get; set; }
        public string ContainerUrl { get; private set; } = "";

        public static async Task<FakeGcs> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            var gcs = new FakeGcs(app);

            app.MapGet("/computeMetadata/v1/instance/service-accounts/default/token", (HttpRequest request) =>
                request.Headers["Metadata-Flavor"] == "Google"
                    ? Results.Json(new { access_token = Token, expires_in = 3599, token_type = "Bearer" })
                    : Results.StatusCode(403));

            app.MapGet($"/storage/v1/b/{Bucket}/o", (HttpRequest request, string prefix) =>
                !IsAuthorized(request) ? Results.StatusCode(401)
                : Results.Json(new { items = gcs.Objects.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Select(name => new { name }) }));

            app.MapPost($"/upload/storage/v1/b/{Bucket}/o", async (HttpRequest request, string name, string uploadType, long ifGenerationMatch) =>
            {
                if (!IsAuthorized(request))
                {
                    return Results.StatusCode(401);
                }

                if (gcs.RejectUploads)
                {
                    return Results.StatusCode(403);
                }

                if (uploadType != "media" || ifGenerationMatch != 0)
                {
                    return Results.StatusCode(400);
                }

                // Job 沒有刪除權限，對已存在的物件上傳可能被當成覆寫而拒絕；腳本不能依賴一定會得到 412。
                using var body = new MemoryStream();
                await request.Body.CopyToAsync(body);
                return gcs.Objects.TryAdd(name, body.ToArray()) ? Results.Json(new { name }) : Results.StatusCode(403);
            });

            await app.StartAsync(Ct);
            var port = new Uri(app.Urls.Single()).Port;
            await TestcontainersSettings.ExposeHostPortsAsync((ushort)port, Ct);
            gcs.ContainerUrl = $"http://host.testcontainers.internal:{port}";
            return gcs;
        }

        public ValueTask DisposeAsync() => _app.DisposeAsync();

        private static bool IsAuthorized(HttpRequest request) => request.Headers.Authorization == $"Bearer {Token}";
    }
}
