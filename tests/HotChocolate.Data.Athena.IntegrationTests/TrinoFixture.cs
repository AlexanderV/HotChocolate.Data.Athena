using System.Net.Http.Json;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

/// <summary>
/// Starts Trino, the engine behind Athena v3, and fills the <c>memory</c> catalog with test data.
/// An <c>iceberg</c> catalog on the file system of the container holds a table with two snapshots.
/// </summary>
public sealed class TrinoFixture : IAsyncLifetime
{
    private readonly IContainer _container = new ContainerBuilder("trinodb/trino:435")
        .WithPortBinding(8080, assignRandomHostPort: true)
        .WithResourceMapping(
            "connector.name=iceberg\niceberg.catalog.type=TESTING_FILE_METASTORE\nhive.metastore.catalog.dir=file:///tmp/iceberg\n"u8.ToArray(),
            "/etc/trino/catalog/iceberg.properties")
        .Build();

    public TrinoQueryRunner Runner { get; private set; } = null!;

    /// <summary>The snapshot of <c>iceberg.lake.events</c> that has three of its four rows.</summary>
    public long FirstSnapshot { get; private set; }

    /// <summary>A moment at which <see cref="FirstSnapshot"/> was the current one.</summary>
    public DateTimeOffset FirstSnapshotTime { get; private set; }

    public async Task InitializeAsync()
    {
        await _container.StartAsync();

        Runner = new TrinoQueryRunner(new HttpClient
        {
            BaseAddress = new Uri($"http://{_container.Hostname}:{_container.GetMappedPublicPort(8080)}")
        });

        await WaitUntilReadyAsync();

        await Runner.ExecuteAsync(
            """
            CREATE TABLE memory.default.orders (
                id varchar,
                day varchar,
                customer varchar,
                amount decimal(10, 2),
                qty integer,
                created timestamp(3),
                tags array(varchar),
                address row(city varchar, zip integer),
                lines array(row(sku varchar, qty integer))
            )
            """);

        await CreateCustomersAsync();
        await CreateShipmentsAsync();
        await CreatePensAsync();
        await CreateDirtyRowsAsync();
        await CreateActivityLogAsync();
        await CreateShardsAsync();
        await CreateUnrankedAsync();
        await CreateVisitsAsync();
        await CreateGadgetsAsync();
        await CreateEnvelopesAsync();
        await CreateMomentsAsync();
        await CreateCalendarsAsync();
        await CreateBasketsAsync();
        await CreateLedgerAsync();
        await CreateChangesAsync();
        await CreateAccountsAsync();
        await CreateLakeAsync();
        await CreateCratesAsync();

        await Runner.ExecuteAsync(
            "CREATE TABLE memory.default.metrics (id varchar, score double, ratio real, history array(double))");
        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.metrics VALUES
            ('m-1', 1.5e0, REAL '2.0', ARRAY[1.5e0]),
            ('m-2', nan(), CAST(infinity() AS real), ARRAY[nan(), 1e0]),
            ('m-3', -infinity(), NULL, NULL)
            """);

        // COST-08: one date stored as text in two formats, as three numbers and as three padded texts.
        await Runner.ExecuteAsync(
            "CREATE TABLE memory.default.daily (id varchar, dt varchar, eu varchar, year integer, month integer, day integer, y varchar, m varchar, d varchar)");
        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.daily VALUES
            ('d-1', '2023/12/31', '31.12.2023', 2023, 12, 31, '2023', '12', '31'),
            ('d-2', '2024/01/05', '05.01.2024', 2024, 1, 5, '2024', '01', '05'),
            ('d-3', '2024/01/20', '20.01.2024', 2024, 1, 20, '2024', '01', '20'),
            ('d-4', '2024/02/01', '01.02.2024', 2024, 2, 1, '2024', '02', '01'),
            ('d-5', '2025/01/01', '01.01.2025', 2025, 1, 1, '2025', '01', '01')
            """);

        await Runner.ExecuteAsync(
            "CREATE TABLE memory.default.tickets (id varchar, priority integer, status varchar, labels array(varchar))");
        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.tickets VALUES
            ('t-1', 3, 'in-progress', ARRAY['open', 'in-progress']),
            ('t-2', 1, 'done', ARRAY[]),
            ('t-3', NULL, NULL, NULL)
            """);

        // char(n) is padded with spaces and cannot be cast to JSON.
        await Runner.ExecuteAsync(
            "CREATE TABLE memory.default.places (id varchar, code char(5), codes array(char(5)), origin row(country char(3), city varchar))");
        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.places VALUES
            ('p-1', 'ab', ARRAY['ab', 'xyz'], ROW('UA', 'Kyiv')),
            ('p-2', 'abcde', ARRAY[], ROW('PL', 'Lodz')),
            ('p-3', 'ab', NULL, NULL),
            ('p-4', NULL, NULL, NULL)
            """);

        // Rows whose fields have no names, and fields named differently from the properties.
        await Runner.ExecuteAsync(
            "CREATE TABLE memory.default.shapes (id varchar, point row(double, double), track array(row(double, double)), price row(unit_price decimal(10, 2), currency varchar))");
        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.shapes VALUES
            ('s-1', ROW(1.5e0, 7e0), ARRAY[ROW(0e0, 1e0), ROW(2e0, 3e0)], ROW(12.50, 'UAH')),
            ('s-2', ROW(9e0, 2e0), ARRAY[], ROW(3.00, 'USD')),
            ('s-3', NULL, NULL, NULL)
            """);

        // Columns that hold another type than their properties (TYPE-05).
        await Runner.ExecuteAsync("CREATE TABLE memory.default.ticks (id varchar, \"at\" bigint, active varchar, day varchar)");
        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.ticks VALUES
            ('k-1', 1700000000000, 'Y', '2026-03-04'),
            ('k-2', 1700000100000, 'N', '2026-03-05'),
            ('k-3', 1699999900000, 'Y', '2026-03-06'),
            ('k-4', NULL, 'N', NULL)
            """);

        // A row in a row, ordered by the fields of the inner one (MIX-01).
        await Runner.ExecuteAsync(
            "CREATE TABLE memory.default.routes (id varchar, leg row(from_stop row(city varchar, zip integer), km double))");
        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.routes VALUES
            ('r-1', CAST(ROW(ROW('Lviv', 79000), 540e0) AS ROW(from_stop ROW(city varchar, zip integer), km double))),
            ('r-2', CAST(ROW(ROW('Kyiv', 1001), 120.5e0) AS ROW(from_stop ROW(city varchar, zip integer), km double))),
            ('r-3', CAST(ROW(ROW(NULL, NULL), 10e0) AS ROW(from_stop ROW(city varchar, zip integer), km double))),
            ('r-4', NULL)
            """);

        // Columns named in snake_case (TYPE-09).
        await Runner.ExecuteAsync("CREATE TABLE memory.default.pick_lines (id varchar, user_name varchar, line_no integer, price row(unit_price decimal(10, 2), currency_code varchar))");
        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.pick_lines VALUES
            ('p-1', 'Olena', 1, ROW(12.50, 'UAH')),
            ('p-2', 'Taras', 2, ROW(3.00, 'USD')),
            ('p-3', 'Olena', 3, NULL)
            """);

        // Timestamps without a zone: the wall clock (TYPE-07).
        await Runner.ExecuteAsync("CREATE TABLE memory.default.stamps (id varchar, at timestamp(3), at_zone timestamp(3) with time zone)");
        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.stamps VALUES
            ('s-1', TIMESTAMP '2024-01-15 10:30:00.123', TIMESTAMP '2024-01-15 10:30:00.123 +02:00'),
            ('s-2', TIMESTAMP '2024-01-15 23:59:59.000', TIMESTAMP '2024-01-15 23:59:59.000 UTC'),
            ('s-3', TIMESTAMP '2024-01-16 00:00:00.000', NULL)
            """);

        // A column of the type uuid, and the same guids as text (TYPE-06).
        await Runner.ExecuteAsync("CREATE TABLE memory.default.tokens (id varchar, uid uuid, text varchar)");
        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.tokens VALUES
            ('t-1', UUID '3f2504e0-4f89-11d3-9a0c-0305e82c3301', '3f2504e0-4f89-11d3-9a0c-0305e82c3301'),
            ('t-2', UUID '6ba7b810-9dad-11d1-80b4-00c04fd430c8', '6ba7b810-9dad-11d1-80b4-00c04fd430c8'),
            ('t-3', UUID '3f2504e0-4f89-11d3-9a0c-0305e82c3301', NULL),
            ('t-4', NULL, NULL)
            """);

        // Every kind of value a double sorts by, each tie twice.
        await Runner.ExecuteAsync("CREATE TABLE memory.default.readings (id varchar, value double)");
        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.readings VALUES
            ('r-1', 1.5e0), ('r-2', nan()), ('r-3', -infinity()), ('r-4', infinity()),
            ('r-5', NULL), ('r-6', nan()), ('r-7', NULL), ('r-8', 1.5e0)
            """);

        // A table and a schema with dots in their names.
        await Runner.ExecuteAsync("""CREATE SCHEMA memory."dotted.schema" """);
        await Runner.ExecuteAsync("""CREATE TABLE memory."dotted.schema"."daily.sales" AS SELECT 's-1' AS id, 'acme' AS customer""");

        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.orders VALUES
            ('o-1', '2024-01-15', 'acme',   10.50, 1, TIMESTAMP '2024-01-15 10:30:00.000', ARRAY['new', 'vip'], ROW('Kyiv', 1001),  ARRAY[ROW('s-1', 2)]),
            ('o-2', '2024-01-15', 'acme',   20.00, 5, TIMESTAMP '2024-01-15 11:00:00.000', ARRAY['new'],        ROW('Lviv', 79000), ARRAY[ROW('s-2', 1), ROW('s-3', 7)]),
            ('o-3', '2024-01-16', 'globex',  7.25, 2, TIMESTAMP '2024-01-16 09:00:00.000', ARRAY[],             ROW('Kyiv', 1002),  ARRAY[]),
            ('o-4', '2024-01-16', NULL,     99.99, 9, TIMESTAMP '2024-01-16 23:59:59.000', ARRAY['50%_off'],    NULL,               ARRAY[ROW('s-1', 1)]),
            ('o-5', '2024-01-17', 'it''s',   1.00, 3, TIMESTAMP '2024-01-17 00:00:00.000', NULL,                ROW('Odesa', 65000), NULL)
            """);
    }

    private async Task CreateCustomersAsync()
    {
        await Runner.ExecuteAsync("CREATE TABLE memory.default.customers (id varchar, name varchar, tier integer)");
        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.customers VALUES
            ('acme', 'Acme Corp', 1), ('globex', 'Globex', 2), ('initech', 'Initech', 3)
            """);

        // SRC-09: a table whose key is not unique, acme is there twice.
        await Runner.ExecuteAsync("CREATE TABLE memory.default.dup_customers (id varchar, name varchar)");
        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.dup_customers VALUES
            ('acme', 'Acme Corp'), ('acme', 'Acme Corp'), ('globex', 'Globex')
            """);
    }

    // GQL-10: rows of several types in one table.
    // SRC-20: two tables of one entity; the second keeps its columns in another order.
    private async Task CreateShardsAsync()
    {
        await Runner.ExecuteAsync("CREATE TABLE memory.default.shard_a (id varchar, station varchar, value double)");
        await Runner.ExecuteAsync("INSERT INTO memory.default.shard_a VALUES ('r-1', 'north', 1.5), ('r-2', 'south', 2.5)");
        await Runner.ExecuteAsync("CREATE TABLE memory.default.shard_b (value double, station varchar, id varchar)");
        await Runner.ExecuteAsync("INSERT INTO memory.default.shard_b VALUES (4.0, 'north', 'r-3'), (0.5, 'east', 'r-4')");
    }

    private async Task CreateActivityLogAsync()
    {
        await Runner.ExecuteAsync("CREATE TABLE memory.default.activity_log (id integer, kind varchar, actor varchar, url varchar, amount decimal(10, 2), tags array(varchar))");
        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.activity_log VALUES
            (1, 'click', 'ann', '/home', NULL, ARRAY['a', 'b']),
            (2, 'purchase', 'bob', NULL, DECIMAL '9.50', NULL),
            (3, 'refund', 'ann', NULL, DECIMAL '2.00', NULL),
            (4, 'heartbeat', 'bob', NULL, NULL, NULL),
            (5, NULL, 'ann', NULL, NULL, NULL)
            """);
    }

    // GQL-15: rows without a value, NaN and repeated values.
    private async Task CreateUnrankedAsync()
    {
        await Runner.ExecuteAsync("CREATE TABLE memory.default.unranked (id integer, name varchar, score double)");
        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.unranked VALUES
            (1, 'b', 2.0), (2, NULL, nan()), (3, 'a', NULL), (4, 'b', 1.0), (5, NULL, NULL), (6, 'c', nan()), (7, 'a', 2.0)
            """);
    }

    // SRC-15: text columns that do not always hold what the properties are.
    private async Task CreateDirtyRowsAsync()
    {
        await Runner.ExecuteAsync("CREATE TABLE memory.default.dirty_rows (id varchar, qty varchar, price varchar, day varchar)");
        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.dirty_rows VALUES
            ('r-1', '5', '1.50', '2024-01-05'),
            ('r-2', 'x', 'abc', '2024-13-45'),
            ('r-3', '7', '2.25', '2024-02-01'),
            ('r-4', NULL, NULL, NULL)
            """);
    }

    // SRC-12: relations by a key of two columns.
    private async Task CreateShipmentsAsync()
    {
        await Runner.ExecuteAsync("CREATE TABLE memory.default.shipments (name varchar, region varchar, number bigint)");
        await Runner.ExecuteAsync("INSERT INTO memory.default.shipments VALUES ('First', 'eu', BIGINT '1'), ('Second', 'eu', BIGINT '2'), ('Third', 'us', BIGINT '1')");
        await Runner.ExecuteAsync("CREATE TABLE memory.default.parcels (id varchar, region varchar, number bigint)");
        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.parcels VALUES
            ('p-1', 'eu', BIGINT '1'), ('p-2', 'us', BIGINT '1'), ('p-3', 'eu', BIGINT '1'), ('p-4', 'eu', BIGINT '9')
            """);
        await Runner.ExecuteAsync("CREATE TABLE memory.default.depots (name varchar, region varchar, number bigint)");
        await Runner.ExecuteAsync("INSERT INTO memory.default.depots VALUES ('Depot eu-1', 'eu', BIGINT '1'), ('Depot eu-1 again', 'eu', BIGINT '1')");
    }

    // HC-06: pens with the logs of their animals; the logs of east are on two days, one log of south has no weight.
    private async Task CreatePensAsync()
    {
        await Runner.ExecuteAsync("CREATE TABLE memory.default.pens (id varchar, day varchar)");
        await Runner.ExecuteAsync("INSERT INTO memory.default.pens VALUES ('north', 'd1'), ('south', 'd1'), ('east', 'd2'), ('west', 'd1')");
        await Runner.ExecuteAsync("CREATE TABLE memory.default.pen_logs (id varchar, pen varchar, day varchar, species varchar, weight integer)");
        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.pen_logs VALUES
            ('n-1', 'north', 'd1', 'lion', 10), ('n-2', 'north', 'd1', 'puma', 30), ('n-3', 'north', 'd1', 'tiger', 20),
            ('n-4', 'north', 'd1', 'lynx', 40), ('n-5', 'north', 'd1', 'ocelot', 50),
            ('s-1', 'south', 'd1', 'owl', 5), ('s-2', 'south', 'd1', 'hawk', 7), ('s-3', 'south', 'd1', 'heron', NULL),
            ('e-1', 'east', 'd2', 'ibex', 3), ('e-2', 'east', 'd2', 'yak', 8), ('e-3', 'east', 'd2', 'goat', 4),
            ('x-1', 'east', 'd1', 'hare', 1)
            """);
    }

    // HC-10: a table with every type a column can have, read without a class.
    private async Task CreateCratesAsync()
    {
        await Runner.ExecuteAsync(
            """
            CREATE TABLE memory.default.crates (
                id varchar,
                qty integer,
                small smallint,
                tiny tinyint,
                total bigint,
                ratio real,
                score double,
                amount decimal(10, 2),
                big decimal(38, 10),
                paid boolean,
                created timestamp(3),
                seen timestamp(3) with time zone,
                shipped date,
                opens time(3),
                ref uuid,
                payload json,
                code char(3),
                tags array(varchar),
                counts array(bigint),
                attrs map(varchar, bigint),
                address row(city varchar, zip integer),
                lines array(row(sku varchar, qty integer)),
                point row(double, double)
            )
            """);

        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.crates VALUES
            ('c-1', 3, SMALLINT '2', TINYINT '-4', BIGINT '42', REAL '0.5', 1.25e0, DECIMAL '12.50', DECIMAL '1234567890123456789012345678.1234567890', true,
             TIMESTAMP '2024-03-04 05:06:07.123', TIMESTAMP '2024-03-04 05:06:07.123 UTC', DATE '2024-03-04', TIME '08:30:00.000',
             UUID '11111111-2222-3333-4444-555555555555', JSON '{"a":1}', CAST('ab' AS char(3)),
             ARRAY['a', 'b'], ARRAY[BIGINT '1', NULL, BIGINT '3'], MAP(ARRAY['hits'], ARRAY[BIGINT '7']),
             CAST(ROW('Kyiv', 1001) AS ROW(city varchar, zip integer)),
             ARRAY[CAST(ROW('s-1', 2) AS ROW(sku varchar, qty integer))],
             ROW(1.5e0, 2.5e0)),
            ('c-2', 9, NULL, NULL, BIGINT '7', NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL),
            ('c-3', 5, SMALLINT '1', TINYINT '1', BIGINT '100', REAL '1.5', 2.5e0, DECIMAL '0.01', DECIMAL '1.0000000000', false,
             TIMESTAMP '2024-03-05 00:00:00.000', TIMESTAMP '2024-03-05 00:00:00.000 UTC', DATE '2024-03-05', TIME '09:00:00.000',
             UUID '99999999-2222-3333-4444-555555555555', JSON '[1,2]', CAST('abc' AS char(3)),
             ARRAY[], ARRAY[], MAP(ARRAY[], ARRAY[]), NULL, ARRAY[], NULL)
            """);
    }

    // An Iceberg table for time travel: three rows in the first snapshot, four in the second.
    private async Task CreateLakeAsync()
    {
        await Runner.ExecuteAsync("CREATE SCHEMA iceberg.lake");
        await Runner.ExecuteAsync("CREATE TABLE iceberg.lake.events (id varchar, kind varchar)");

        // COST-09: hidden partitioning.
        await Runner.ExecuteAsync(
            "CREATE TABLE iceberg.lake.clicks (id varchar, ts timestamp(6), user_id bigint) "
            + "WITH (partitioning = ARRAY['day(ts)', 'bucket(user_id, 4)'])");
        await Runner.ExecuteAsync(
            """
            INSERT INTO iceberg.lake.clicks VALUES
            ('c-1', TIMESTAMP '2024-01-01 10:00:00', 1),
            ('c-2', TIMESTAMP '2024-01-01 23:59:59.999999', 2),
            ('c-3', TIMESTAMP '2024-01-02 00:00:00', 1),
            ('c-4', TIMESTAMP '2024-02-10 12:00:00', 3)
            """);
        await Runner.ExecuteAsync("INSERT INTO iceberg.lake.events VALUES ('e-1', 'view'), ('e-2', 'click'), ('e-3', 'view')");

        var snapshot = await Runner.ExecuteAsync(
            """SELECT snapshot_id, to_unixtime(committed_at) FROM iceberg.lake."events$snapshots" ORDER BY committed_at DESC LIMIT 1""");

        FirstSnapshot = long.Parse(snapshot.Rows[0][0]!);

        var committed = double.Parse(snapshot.Rows[0][1]!, System.Globalization.CultureInfo.InvariantCulture);
        FirstSnapshotTime = DateTimeOffset.FromUnixTimeMilliseconds((long)(committed * 1000) + 700);

        // The next snapshot has to be clearly later than the moment above.
        await Task.Delay(1500);
        await Runner.ExecuteAsync("INSERT INTO iceberg.lake.events VALUES ('e-4', 'click')");
    }

    // Numbers of more digits than System.Decimal holds.
    private async Task CreateAccountsAsync()
    {
        await Runner.ExecuteAsync(
            "CREATE TABLE memory.default.accounts (id varchar, balance decimal(38, 2), history array(decimal(38, 2)), units decimal(38, 0))");
        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.accounts VALUES
            ('a-1', DECIMAL '123456789012345678901234567890123456.78', ARRAY[DECIMAL '123456789012345678901234567890123456.78', DECIMAL '0.50'], DECIMAL '12345678901234567890123456789012345678'),
            ('a-2', DECIMAL '-0.05', ARRAY[], DECIMAL '7'),
            ('a-3', NULL, NULL, NULL)
            """);
    }

    // FLT-10: arrays to cut.
    private async Task CreateBasketsAsync()
    {
        await Runner.ExecuteAsync(
            "CREATE TABLE memory.default.baskets (id varchar, items array(varchar), quantities array(bigint), lines array(row(sku varchar, qty bigint)))");

        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.baskets VALUES
            ('b-1', ARRAY['apple', 'banana', 'cherry', 'avocado'], ARRAY[BIGINT '5', BIGINT '20', BIGINT '3', BIGINT '100'],
             ARRAY[CAST(ROW('s-1', BIGINT '1') AS ROW(sku varchar, qty bigint)), CAST(ROW('s-2', BIGINT '2') AS ROW(sku varchar, qty bigint)), CAST(ROW('s-3', BIGINT '3') AS ROW(sku varchar, qty bigint))]),
            ('b-2', ARRAY[], ARRAY[], ARRAY[]),
            ('b-3', NULL, NULL, NULL)
            """);
    }

    // AGG-05 - AGG-12: postings of two accounts over three days.
    private async Task CreateLedgerAsync()
    {
        await Runner.ExecuteAsync(
            "CREATE TABLE memory.default.ledger (id varchar, account varchar, day date, kind varchar, amount decimal(10, 2), qty integer, ok boolean, tags array(varchar), note varchar)");

        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.ledger VALUES
            ('l-1', 'a', DATE '2024-01-01', 'sale',   10.00, 1, true,  ARRAY['x', 'y'], 'first'),
            ('l-2', 'a', DATE '2024-01-02', 'sale',   20.00, 2, true,  ARRAY['x'],      'second'),
            ('l-3', 'a', DATE '2024-01-02', 'refund', -5.00, 1, false, ARRAY['y'],      NULL),
            ('l-4', 'a', DATE '2024-01-03', 'sale',   30.00, 3, true,  ARRAY[],         'fourth'),
            ('l-5', 'b', DATE '2024-01-01', 'sale',   40.00, 4, false, ARRAY['x', 'z'], 'b1'),
            ('l-6', 'b', DATE '2024-01-03', 'sale',   60.00, 6, true,  NULL,            'b2')
            """);
    }

    // AGG-10: every change of a record is a row; the newest version of each id is the current state.
    private async Task CreateChangesAsync()
    {
        await Runner.ExecuteAsync(
            "CREATE TABLE memory.default.changes (id varchar, region varchar, status varchar, amount bigint, version integer, op varchar)");

        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.changes VALUES
            ('c-1', 'eu', 'open',   10, 1, 'insert'),
            ('c-1', 'eu', 'closed', 12, 2, 'update'),
            ('c-2', 'eu', 'open',   20, 1, 'insert'),
            ('c-3', 'us', 'open',   30, 1, 'insert'),
            ('c-3', 'us', 'open',   35, 2, 'update'),
            ('c-3', 'us', 'open',    0, 3, 'delete'),
            ('c-4', 'us', 'closed', 40, 1, 'insert')
            """);
    }

    // FLT-09: fixed dates, the weekday of each is in the comment.
    private async Task CreateCalendarsAsync()
    {
        await Runner.ExecuteAsync(
            "CREATE TABLE memory.default.calendars (id varchar, day date, seen timestamp(3) with time zone, created timestamp(3), days array(date))");

        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.calendars VALUES
            ('c-1', DATE '2024-03-15', TIMESTAMP '2024-03-15 10:30:00.000 UTC', TIMESTAMP '2024-03-15 10:30:00.000', ARRAY[DATE '2024-03-15']),
            ('c-2', DATE '2024-03-16', TIMESTAMP '2024-03-16 23:45:00.000 UTC', TIMESTAMP '2024-03-16 23:45:00.000', ARRAY[DATE '2024-03-16']),
            ('c-3', DATE '2024-04-01', TIMESTAMP '2024-04-01 00:00:00.000 UTC', TIMESTAMP '2024-04-01 00:00:00.000', ARRAY[DATE '2024-04-01']),
            ('c-4', DATE '2023-12-31', TIMESTAMP '2023-12-31 12:00:00.000 UTC', TIMESTAMP '2023-12-31 12:00:00.000', ARRAY[DATE '2023-12-31']),
            ('c-5', NULL, NULL, NULL, NULL)
            """);
    }

    // FLT-08: rows placed relative to the moment the table is made.
    private async Task CreateMomentsAsync()
    {
        await Runner.ExecuteAsync(
            "CREATE TABLE memory.default.moments (id varchar, day date, seen timestamp(3) with time zone, created timestamp(3), days array(date))");

        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.moments VALUES
            ('r-1', current_date - INTERVAL '1' DAY, current_timestamp - INTERVAL '1' HOUR, localtimestamp - INTERVAL '1' HOUR, ARRAY[current_date - INTERVAL '1' DAY]),
            ('r-2', current_date - INTERVAL '10' DAY, current_timestamp - INTERVAL '3' DAY, localtimestamp - INTERVAL '3' DAY, ARRAY[current_date - INTERVAL '10' DAY]),
            ('r-3', current_date + INTERVAL '2' DAY, current_timestamp + INTERVAL '2' HOUR, localtimestamp + INTERVAL '2' HOUR, ARRAY[current_date + INTERVAL '2' DAY]),
            ('r-4', current_date + INTERVAL '20' DAY, current_timestamp + INTERVAL '20' DAY, localtimestamp + INTERVAL '20' DAY, ARRAY[current_date + INTERVAL '20' DAY]),
            ('r-5', NULL, NULL, NULL, NULL)
            """);
    }

    // FLT-05: JSON as text; e-3 is not JSON at all.
    private async Task CreateEnvelopesAsync()
    {
        await Runner.ExecuteAsync("CREATE TABLE memory.default.envelopes (id varchar, payload varchar)");

        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.envelopes VALUES
            ('e-1', '{"user":{"id":"u-1"},"total":50,"paid":true,"tags":["vip","x"],"stats":{"ratio":0.7},"odd key":"q"}'),
            ('e-2', '{"user":{"id":"U-2"},"total":5,"paid":false,"tags":[],"stats":{"ratio":0.2}}'),
            ('e-3', 'not json'),
            ('e-4', NULL)
            """);
    }

    // FLT-04: maps to filter by.
    private async Task CreateGadgetsAsync()
    {
        await Runner.ExecuteAsync("CREATE TABLE memory.default.gadgets (id varchar, attributes map(varchar, varchar), counters map(varchar, bigint))");

        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.gadgets VALUES
            ('g-1', MAP(ARRAY['color', 'size'], ARRAY['red', 'L']), MAP(ARRAY['hits'], ARRAY[BIGINT '50'])),
            ('g-2', MAP(ARRAY['color'], ARRAY['blue']), MAP(ARRAY['hits', 'misses'], ARRAY[BIGINT '5', BIGINT '1'])),
            ('g-3', MAP(ARRAY[]  , ARRAY[]), NULL),
            ('g-4', NULL, NULL)
            """);
    }

    // Types the engine prints with a zone or refuses to cast to JSON.
    private async Task CreateVisitsAsync()
    {
        await Runner.ExecuteAsync(
            """
            CREATE TABLE memory.default.visits (
                id varchar,
                seen timestamp(3) with time zone,
                days array(date),
                stay row("from" timestamp(3), until timestamp(3) with time zone),
                times array(time(3)),
                hashes array(varbinary),
                badges map(varchar, uuid),
                slot row(opens time(3), token varbinary, note varchar),
                slots array(row(opens time(3), token varbinary, note varchar))
            )
            """);

        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.visits VALUES
            ('v-1',
             TIMESTAMP '2024-01-15 10:30:00.000 Europe/Kyiv',
             ARRAY[DATE '2024-01-15', NULL],
             ROW(TIMESTAMP '2024-01-15 10:30:00.000', TIMESTAMP '2024-01-16 08:00:00.000 +02:00'),
             ARRAY[TIME '10:30:00.000'],
             ARRAY[X'0A0B'],
             MAP(ARRAY['gold'], ARRAY[UUID '12151fd2-7586-11e9-8f9e-2a86e4085a59']),
             ROW(TIME '09:00:00.000', X'FF', 'n'),
             ARRAY[ROW(TIME '09:00:00.000', X'FF', 'n'), NULL]),
            ('v-2', TIMESTAMP '2024-07-15 10:30:00.000 -05:00', NULL, NULL, NULL, NULL, NULL, NULL, NULL)
            """);
    }

    public async Task DisposeAsync() => await _container.DisposeAsync();

    public async Task<JsonElement> ExecuteAsync(
        string query,
        Action<AthenaOptions>? configure = null,
        Action<IServiceCollection>? configureServices = null,
        Action<IRequestExecutorBuilder>? configureSchema = null)
    {
        var json = await ExecuteRawAsync(query, configure, configureServices, configureSchema);
        var document = JsonDocument.Parse(json);

        Assert.False(document.RootElement.TryGetProperty("errors", out _), json);
        return document.RootElement.GetProperty("data");
    }

    /// <summary>Executes <paramref name="query"/> and returns the response as it is, errors included.</summary>
    public async Task<string> ExecuteRawAsync(
        string query,
        Action<AthenaOptions>? configure = null,
        Action<IServiceCollection>? configureServices = null,
        Action<IRequestExecutorBuilder>? configureSchema = null)
    {
        var services = new ServiceCollection();
        configureServices?.Invoke(services);

        var builder = services
            .AddSingleton<IAthenaQueryRunner>(Runner)
            .AddAthenaGateway(configure)
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddAthenaSorting();

        configureSchema?.Invoke(builder);

        var executor = await builder.BuildRequestExecutorAsync();

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    // The port answers before the engine accepts queries, and the engine answers `SELECT 1` before a node
    // that runs tasks has registered: a write at that moment fails with "Invalid bucketCount: 0". The wait ends with a write that passes.
    private async Task WaitUntilReadyAsync()
    {
        var deadline = DateTime.UtcNow.AddMinutes(3);

        while (true)
        {
            try
            {
                var nodes = await Runner.ExecuteAsync("SELECT count(*) FROM system.runtime.nodes WHERE state = 'active'");

                if (long.Parse(nodes.Rows[0][0]!) > 0)
                {
                    // An active node is not yet a node that takes a write; only a write that passes says so.
                    await Runner.ExecuteAsync("CREATE TABLE memory.default.athena_ready AS SELECT 1 AS x");
                    await Runner.ExecuteAsync("DROP TABLE memory.default.athena_ready");

                    return;
                }
            }
            catch (Exception) when (DateTime.UtcNow < deadline)
            {
            }

            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("Trino has no active node after three minutes.");
            }

            await Task.Delay(1000);
        }
    }
}

/// <summary>
/// Runs statements through the REST API of Trino and returns the values as text, like Athena does.
/// </summary>
public sealed class TrinoQueryRunner(HttpClient client) : IAthenaQueryRunner
{
    public List<string> Statements { get; } = [];

    /// <summary>The number of statements that came with execution parameters.</summary>
    public int Parameterized;

    public async Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
    {
        lock (Statements)
        {
            Statements.Add(statement.Sql);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/statement")
        {
            Content = new StringContent(ToTrinoSql(statement))
        };
        request.Headers.Add("X-Trino-User", "test");

        using var response = await client.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        var columns = new List<string>();
        var rows = new List<IReadOnlyList<string?>>();
        var page = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);

        while (true)
        {
            if (page.TryGetProperty("error", out var error))
            {
                throw new GraphQLException($"Trino: {error.GetProperty("message").GetString()}\n{statement.Sql}");
            }

            if (columns.Count == 0 && page.TryGetProperty("columns", out var pageColumns))
            {
                columns.AddRange(pageColumns.EnumerateArray().Select(c => c.GetProperty("name").GetString()!));
            }

            if (page.TryGetProperty("data", out var data))
            {
                rows.AddRange(data.EnumerateArray().Select(row => row.EnumerateArray().Select(ToText).ToArray()));
            }

            if (!page.TryGetProperty("nextUri", out var nextUri))
            {
                return new AthenaResultSet(columns, rows);
            }

            page = await client.GetFromJsonAsync<JsonElement>(nextUri.GetString(), cancellationToken);
        }
    }

    // Athena binds the parameters itself; EXECUTE IMMEDIATE is the same binding in Trino.
    private string ToTrinoSql(AthenaStatement statement)
    {
        if (statement.Parameters.Count == 0)
        {
            return statement.Sql;
        }

        Interlocked.Increment(ref Parameterized);

        var text = statement.Sql.Replace("'", "''");
        return $"EXECUTE IMMEDIATE '{text}' USING {string.Join(", ", statement.Parameters)}";
    }

    private static string? ToText(JsonElement value)
        => value.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => value.GetString(),
            _ => value.GetRawText()
        };
}

[CollectionDefinition(Name)]
public sealed class TrinoCollection : ICollectionFixture<TrinoFixture>
{
    public const string Name = "Trino";
}
