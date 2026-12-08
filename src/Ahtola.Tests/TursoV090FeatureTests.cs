using System.Diagnostics;
using System.Globalization;
using System.Text;
using AwesomeAssertions;
using Ahtola.Tests.Sqltest;
using ManagedSqlite = Ahtola.Data.Sqlite;

namespace Ahtola.Tests;

/// <summary>
/// Features and fixes from the turso-src v0.8.1 to v0.9.0-pre.9 gap audit
/// (docs/turso-remaining-gap-plan.md): SELECT DISTINCT ON, LATERAL subqueries,
/// PRAGMA collation_list, the join and query nesting limits, subqueries and excluded.rowid
/// in UPSERT DO UPDATE, and linear preparation of nested derived tables.
/// </summary>
public sealed class TursoV090FeatureTests
{
    [Test]
    public void DistinctOnKeepsTheFirstRowOfEachKeyInOrderByOrder()
    {
        using var connection = Open(
            "CREATE TABLE emp(dept TEXT, name TEXT, salary INTEGER)",
            "INSERT INTO emp VALUES ('a', 'x', 10), ('a', 'y', 30), ('b', 'z', 20), ('b', 'w', 5), ('c', 'v', 1)");

        Query(connection, "SELECT DISTINCT ON (dept) dept, name FROM emp ORDER BY dept, salary DESC")
            .Should().Equal("a|y", "b|z", "c|v");
        Query(connection, "SELECT DISTINCT ON (1) dept, salary FROM emp ORDER BY 1, 2 LIMIT 1 OFFSET 1")
            .Should().Equal("b|5");
    }

    [Test]
    public void DistinctOnInADerivedTableStillDeduplicates()
    {
        using var connection = Open(
            "CREATE TABLE t(k INTEGER, v INTEGER)",
            "INSERT INTO t VALUES (1, 1), (1, 2), (2, 3), (2, 4), (3, 5), (3, 6), (4, 7), (4, 8)");

        Query(connection, "SELECT count(*) FROM (SELECT DISTINCT ON (k) k, v FROM t ORDER BY k, v)")
            .Should().Equal("4");
    }

    [Test]
    public void DistinctOnKeysMustLeadTheOrderBy()
    {
        using var connection = Open("CREATE TABLE t(a, b)");

        var act = () => Query(connection, "SELECT DISTINCT ON (a) a, b FROM t ORDER BY b");

        act.Should().Throw<ManagedSqlite.SqliteException>()
            .WithMessage("*SELECT DISTINCT ON expressions must match initial ORDER BY expressions*");
    }

    [Test]
    public void LateralSubqueryReadsTheRowsOnItsLeft()
    {
        using var connection = Open(
            "CREATE TABLE t1(a INTEGER)",
            "INSERT INTO t1 VALUES (1), (2), (3)",
            "CREATE TABLE t2(a INTEGER, b TEXT)",
            "INSERT INTO t2 VALUES (1, 'x'), (1, 'y'), (3, 'z')");

        Query(connection, "SELECT t1.a, s.b FROM t1, LATERAL (SELECT b FROM t2 WHERE t2.a = t1.a ORDER BY b LIMIT 1) AS s ORDER BY t1.a")
            .Should().Equal("1|x", "3|z");
        Query(connection, "SELECT t1.a, s.n FROM t1 LEFT JOIN LATERAL (SELECT count(*) AS n FROM t2 WHERE t2.a = t1.a) AS s ON true ORDER BY t1.a")
            .Should().Equal("1|2", "2|0", "3|1");
    }

    [Test]
    public void LateralReferenceThroughARightJoinIsRejected()
    {
        using var connection = Open("CREATE TABLE t1(a)", "CREATE TABLE t2(a)");

        var act = () => Query(connection, "SELECT * FROM t1 RIGHT JOIN LATERAL (SELECT t1.a) AS s ON true");

        act.Should().Throw<ManagedSqlite.SqliteException>()
            .WithMessage("*the combining JOIN type must be INNER or LEFT for a LATERAL reference*");
    }

    [Test]
    public void LateralWithoutParenthesesStaysATableName()
    {
        using var connection = Open("CREATE TABLE t1(a)");

        var act = () => Query(connection, "SELECT * FROM t1, LATERAL");

        act.Should().Throw<ManagedSqlite.SqliteException>().WithMessage("*no such table: LATERAL*");
    }

    [Test]
    public void PragmaCollationListListsRegisteredThenBuiltInCollations()
    {
        using var connection = Open();
        connection.CreateCollation("reverse", static (left, right) => string.CompareOrdinal(right, left));

        Query(connection, "PRAGMA collation_list")
            .Should().Equal("0|reverse", "1|RTRIM", "2|NOCASE", "3|BINARY");
        Query(connection, "SELECT name FROM pragma_collation_list ORDER BY seq DESC LIMIT 1")
            .Should().Equal("BINARY");
    }

    [Test]
    public void PragmaAutomaticIndexIsAConnectionSettingThatDefaultsToOn()
    {
        using var connection = Open();

        Query(connection, "PRAGMA automatic_index").Should().Equal("1");
        Query(connection, "PRAGMA automatic_index = OFF").Should().BeEmpty();
        Query(connection, "PRAGMA automatic_index").Should().Equal("0");
        Query(connection, "SELECT * FROM pragma_automatic_index").Should().Equal("0");
        Query(connection, "PRAGMA automatic_index = ON").Should().BeEmpty();
        Query(connection, "PRAGMA automatic_index").Should().Equal("1");
    }

    [Test]
    public void JoinOfMoreThanSixtyFourTablesIsRejected()
    {
        using var connection = Open("CREATE TABLE t(a)");
        var from = string.Join(", ", Enumerable.Range(0, 65).Select(static index => $"t AS t{index}"));

        var act = () => Query(connection, $"SELECT count(*) FROM {from}");

        act.Should().Throw<ManagedSqlite.SqliteException>().WithMessage("*at most 64 tables in a join*");
        Query(connection, $"SELECT count(*) FROM {string.Join(", ", Enumerable.Range(0, 64).Select(static index => $"t AS t{index}"))}")
            .Should().Equal("0");
    }

    [Test]
    public void DeeplyNestedQueriesFailWithANestingErrorInsteadOfOverflowingTheStack()
    {
        using var connection = Open();
        var sql = new StringBuilder("SELECT 1");
        for (var level = 0; level < 600; level++)
            sql.Insert(0, "SELECT (").Append(')');

        var act = () => Query(connection, sql.ToString());

        act.Should().Throw<ManagedSqlite.SqliteException>().WithMessage("*Query is nested too deeply*");
    }

    [Test]
    public void UpsertDoUpdateRunsSubqueriesAndUncorrelatedOnesOnlyOnce()
    {
        using var connection = Open(
            "CREATE TABLE s1(id INTEGER PRIMARY KEY, c)",
            "INSERT INTO s1 VALUES (1, 0), (2, 0)",
            "INSERT INTO s1 VALUES (3, 0), (1, 0), (4, 0), (2, 0) ON CONFLICT(id) DO UPDATE SET c = (SELECT count(*) FROM s1)",
            "CREATE TABLE s2(id INTEGER PRIMARY KEY, c, d)",
            "CREATE TABLE s2x(x)",
            "INSERT INTO s2x VALUES (1), (2), (5)",
            "INSERT INTO s2 VALUES (1, 0, 0), (2, 0, 0)",
            "INSERT INTO s2 VALUES (1, 5, 0), (2, 105, 0) ON CONFLICT(id) DO UPDATE SET c = (SELECT (SELECT excluded.c) + 100), d = (SELECT count(*) FROM s2x WHERE x > s2.id)");

        // The count runs at the first conflict, after row 3 is inserted and before row 4.
        Query(connection, "SELECT * FROM s1 ORDER BY id").Should().Equal("1|3", "2|3", "3|0", "4|0");
        Query(connection, "SELECT * FROM s2 ORDER BY id").Should().Equal("1|105|2", "2|205|1");
    }

    [Test]
    public void UpsertDoUpdateSubqueryReadsACteOfTheInsert()
    {
        using var connection = Open(
            "CREATE TABLE tc(id INTEGER PRIMARY KEY, c)",
            "INSERT INTO tc VALUES (1, 0)",
            "WITH k AS (SELECT 42 AS v) INSERT INTO tc VALUES (1, 5) ON CONFLICT(id) DO UPDATE SET c = (SELECT v FROM k)");

        Query(connection, "SELECT * FROM tc").Should().Equal("1|42");
    }

    [Test]
    public void UpsertExcludedRowidReadsTheProposedRowid()
    {
        using var connection = Open(
            "CREATE TABLE s(id INTEGER PRIMARY KEY, v INT UNIQUE, w TEXT)",
            "INSERT INTO s VALUES (1, 10, 'a')",
            "INSERT INTO s(v, w) VALUES (10, 'b') ON CONFLICT(v) DO UPDATE SET w = excluded.w || excluded.id || excluded.rowid",
            "CREATE TABLE p(a INTEGER PRIMARY KEY, rowid TEXT)",
            "INSERT INTO p VALUES (1, 'x')",
            "INSERT INTO p VALUES (1, 'y') ON CONFLICT DO UPDATE SET rowid = excluded.rowid");

        Query(connection, "SELECT * FROM s").Should().Equal("1|10|b22");
        // A column named rowid hides the rowid.
        Query(connection, "SELECT * FROM p").Should().Equal("1|y");
    }

    [Test]
    public void NestedDerivedTablesPrepareInLinearTime()
    {
        using var connection = Open();
        var star = "SELECT 1 AS a";
        var repeated = "SELECT 1 AS x";
        for (var level = 0; level < 24; level++)
            star = $"SELECT * FROM ({star})";
        for (var level = 0; level < 16; level++)
            repeated = $"SELECT x+x+x+x AS x FROM ({repeated})";

        var stopwatch = Stopwatch.StartNew();
        Query(connection, star).Should().Equal("1");
        Query(connection, repeated).Should().Equal("4294967296");

        // Before the fix 24 levels of SELECT * took about a minute and 16 levels of x+x+x+x
        // did not finish; both now take milliseconds.
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(20));
    }

    [Test]
    public void SqlstateExpectationsAreSkippedOnTheManagedBackend()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ahtola-sqlstate-{Guid.NewGuid():N}.sqltest");
        File.WriteAllText(
            path,
            """
            @database :memory:

            test sqlstate-only {
                SELECT x;
            }
            @sqlstate 42703
            expect error {
                no such column: x
            }

            test plain {
                SELECT 1;
            }
            expect {
                1
            }
            """);
        try
        {
            var file = SqltestCorpus.LoadFile("sqlstate.sqltest", path);

            file.Tests.Single(static test => test.Name == "sqlstate-only").Skips.Should().ContainSingle(static skip => skip.Condition == null);
            file.Tests.Single(static test => test.Name == "plain").Skips.Should().BeEmpty();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestCase(null, System.Data.DbType.String, "text")]
    [TestCase("Binary GUID=True", System.Data.DbType.String, "blob")]
    [TestCase("BinaryGUID=True", System.Data.DbType.Guid, "text")]
    [TestCase(null, System.Data.DbType.Binary, "blob")]
    public void AhtolaConnectionBindsGuidAsTextUnlessBinaryGuidIsSet(string? option, System.Data.DbType dbType, string expected)
    {
        var value = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        using var connection = new AhtolaConnection(
            "Data Source=:memory:" + (option is null ? string.Empty : ";" + option));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT typeof(@g), length(@g)";
        command.Parameters.Add(new AhtolaParameter("@g", dbType, value));

        using var reader = command.ExecuteReader();
        reader.Read().Should().BeTrue();
        reader.GetString(0).Should().Be(expected);
        reader.GetInt64(1).Should().Be(expected == "blob" ? 16 : 36);
    }

    private static ManagedSqlite.SqliteConnection Open(params string[] statements)
    {
        var connection = new ManagedSqlite.SqliteConnection("Data Source=:memory:");
        connection.Open();
        foreach (var statement in statements)
        {
            using var command = connection.CreateCommand();
            command.CommandText = statement;
            command.ExecuteNonQuery();
        }

        return connection;
    }

    private static List<string> Query(ManagedSqlite.SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
        {
            var values = new string[reader.FieldCount];
            for (var index = 0; index < reader.FieldCount; index++)
            {
                values[index] = reader.IsDBNull(index)
                    ? string.Empty
                    : Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture)!;
            }

            rows.Add(string.Join("|", values));
        }

        return rows;
    }
}
