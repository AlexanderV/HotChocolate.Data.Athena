"""Tests of fetch_aws_prices.py against a local HTTP server that serves files in the format of the AWS Price List.

Run from this folder:  python -m unittest test_fetch_aws_prices -v
Needs the packages of requirements.txt. Nothing goes to the network.
"""
from __future__ import annotations

import collections
import contextlib
import http.server
import io
import json
import sys
import tempfile
import threading
import unittest
from pathlib import Path
from unittest import mock

import pyarrow.parquet as pq

sys.path.insert(0, str(Path(__file__).resolve().parent))
import fetch_aws_prices as fetch  # noqa: E402

VERSION = "20261224172308"
PUBLICATION = "2026-12-24T17:23:08Z"


def product(sku: str, family: str = "Compute Instance", region: str = "eu-central-1", **attributes) -> dict:
    return {"sku": sku, "productFamily": family,
            "attributes": {"servicecode": "AmazonEC2", "regionCode": region, **attributes}}


def offer(sku: str, term_code: str, dimensions: list[tuple[str, str | None]], with_code: bool = True) -> dict:
    """One term of a SKU; a dimension is (rate code, price in USD) and a price None is a price in another currency only."""
    body = {
        "offerTermCode": term_code, "sku": sku, "effectiveDate": "2026-12-01T00:00:00Z", "termAttributes": {},
        "priceDimensions": {
            f"{sku}.{term_code}.{rate}": {
                "rateCode": f"{sku}.{term_code}.{rate}", "description": f"price {rate}", "beginRange": "0",
                "endRange": "Inf", "unit": "Hrs", "appliesTo": [],
                "pricePerUnit": {"USD": usd} if usd is not None else {"CNY": "1.0000000000"},
            } for rate, usd in dimensions
        },
    }
    if not with_code:
        del body["offerTermCode"]      # the code is then the end of the key "SKU.CODE"
    return {f"{sku}.{term_code}": body}


def region_file(products: list[dict], on_demand: dict, reserved: dict | None) -> bytes:
    terms: dict = {"OnDemand": on_demand}
    if reserved is not None:
        terms["Reserved"] = reserved
    document = {"formatVersion": "v1.0", "offerCode": "AmazonEC2", "version": VERSION, "publicationDate": PUBLICATION,
                "products": {p["sku"]: p for p in products}, "terms": terms}
    return json.dumps(document).encode()


def fixture_files() -> dict[str, bytes]:
    od, hourly, upfront = "JRTCKXETXF", "6YS6EN2CT7", "2TG2D8R56U"
    frankfurt = region_file(
        [product("F1", instanceType="t3.micro", vcpu="2"),
         product("F2", instanceType="p3.2xlarge", vcpu="8", gpu="1"),
         product("F3", family="Data Transfer"),                          # not an instance: no product, but its price stays
         product("F4", region="eu-central-1-wl1-ber1"),                  # another regionCode: no product
         product("F5", instanceType="m5.large"),                         # an instance without any term
         product("F6", servicecode="AmazonCloudWatch")],                 # another service: no product
        {"F1": offer("F1", od, [(hourly, "0.0120000000")]),
         "F2": {**offer("F2", od, [(hourly, "3.0600000000"), ("ZZZZZZZZZZ", None)])},   # the second price is not in USD
         "F3": offer("F3", od, [("RATE000001", "0.0900000000")]),
         "F4": offer("F4", od, [(hourly, "0.5000000000")], with_code=False)},
        {"F1": {**offer("F1", "HU7G6KETJZ", [(upfront, "100.0000000000"), (hourly, "0.0100000000")]),
                **offer("F1", "NQ3QZPMQV9", [(hourly, "0.0110000000")])}})
    virginia = region_file(
        [product("U1", region="us-east-1"), product("U2", family="Storage", region="us-east-1")],
        {"U1": offer("U1", od, [(hourly, "0.0104000000")]), "U2": offer("U2", od, [("RATE000002", "0.1000000000")])},
        {"U1": offer("U1", "HU7G6KETJZ", [(hourly, "0.0050000000")])})
    africa = region_file([product("A1", region="af-south-1")], {"A1": offer("A1", od, [(hourly, "0.0200000000")])}, None)
    return {"eu-central-1": frankfurt, "us-east-1": virginia, "af-south-1": africa}


EXPECTED_ROWS = [
    # the OnDemand block (regions in the order of their codes, SKUs and prices in the order of the file) ...
    ("OnDemand", "A1", "JRTCKXETXF", "6YS6EN2CT7", 0.02),
    ("OnDemand", "F1", "JRTCKXETXF", "6YS6EN2CT7", 0.012),
    ("OnDemand", "F2", "JRTCKXETXF", "6YS6EN2CT7", 3.06),
    ("OnDemand", "F3", "JRTCKXETXF", "RATE000001", 0.09),
    ("OnDemand", "F4", "JRTCKXETXF", "6YS6EN2CT7", 0.5),
    ("OnDemand", "U1", "JRTCKXETXF", "6YS6EN2CT7", 0.0104),
    ("OnDemand", "U2", "JRTCKXETXF", "RATE000002", 0.1),
    # ... then the Reserved block
    ("Reserved", "F1", "HU7G6KETJZ", "2TG2D8R56U", 100.0),
    ("Reserved", "F1", "HU7G6KETJZ", "6YS6EN2CT7", 0.01),
    ("Reserved", "F1", "NQ3QZPMQV9", "6YS6EN2CT7", 0.011),
    ("Reserved", "U1", "HU7G6KETJZ", "6YS6EN2CT7", 0.005),
]


class _Handler(http.server.BaseHTTPRequestHandler):
    def log_message(self, *args) -> None:
        pass

    def _serve(self, send_body: bool) -> None:
        server = self.server
        if send_body:
            server.hits[self.path] += 1
        fault = server.faults[self.path].pop(0) if send_body and server.faults[self.path] else None
        if fault == "500":
            self.send_error(500)
            return
        if fault == "404":
            self.send_error(404)
            return
        body = server.files.get(self.path)
        if body is None:
            self.send_error(404)
            return
        self.send_response(200)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        if send_body:
            self.wfile.write(body[: len(body) // 2] if fault == "truncate" else body)
        self.close_connection = True

    def do_GET(self) -> None:
        self._serve(True)

    def do_HEAD(self) -> None:
        self._serve(False)


class FetchAwsPricesTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.files = fixture_files()
        cls.server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), _Handler)
        threading.Thread(target=cls.server.serve_forever, daemon=True).start()
        cls.base = f"http://127.0.0.1:{cls.server.server_address[1]}"

    @classmethod
    def tearDownClass(cls) -> None:
        cls.server.shutdown()
        cls.server.server_close()

    def setUp(self) -> None:
        self.server.hits = collections.Counter()
        self.server.faults = collections.defaultdict(list)
        self.server.files = {fetch.INDEX_PATH: json.dumps({
            "formatVersion": "v1.0", "publicationDate": PUBLICATION,
            "regions": {code: {"regionCode": code, "currentVersionUrl": self.region_path(code)} for code in self.files},
        }).encode()}
        for code, body in self.files.items():
            self.server.files[self.region_path(code)] = body
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.out = Path(self.temp.name) / "tmp"
        patcher = mock.patch.object(fetch.time, "sleep")        # no waiting between the retries
        self.sleep = patcher.start()
        self.addCleanup(patcher.stop)

    @staticmethod
    def region_path(code: str) -> str:
        return f"/offers/v1.0/aws/AmazonEC2/{VERSION}/{code}/index.json"

    def run_main(self, *extra: str) -> tuple[int, str, str]:
        out, err = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            code = fetch.main(["--out", str(self.out), "--base-url", self.base, *extra])
        return code, out.getvalue(), err.getvalue()

    def read_prices(self) -> list[tuple]:
        table = pq.read_table(self.out / fetch.PRICES_FILE)
        return list(zip(table["termType"].to_pylist(), table["sku"].to_pylist(), table["termKey"].to_pylist(),
                        table["priceKey"].to_pylist(), table["pricePerUnit_USD"].to_pylist()))

    # --- what is written ------------------------------------------------------------------------------------------

    def test_every_price_is_written_in_blocks_of_the_term_types(self) -> None:
        code, output, _ = self.run_main()
        self.assertEqual(0, code)
        self.assertEqual(EXPECTED_ROWS, self.read_prices())
        self.assertIn("Note: 1 price dimensions have no price in USD and were left out", output)
        self.assertIn("11 prices of 7 SKUs", output)             # the SKUs are counted once each
        self.assertNotIn("more than one region file", output)

    def test_a_price_that_is_in_more_than_one_region_file_is_written_once(self) -> None:
        od, hourly = "JRTCKXETXF", "6YS6EN2CT7"
        # Africa comes first by its code and repeats U1 of Virginia with the same price and U2 with another one.
        self.server.files[self.region_path("af-south-1")] = region_file(
            [product("A1", region="af-south-1")],
            {"A1": offer("A1", od, [(hourly, "0.0200000000")]),
             "U1": offer("U1", od, [(hourly, "0.0104000000")]),
             "U2": offer("U2", od, [("RATE000002", "0.2000000000")])}, None)
        code, output, _ = self.run_main()
        self.assertEqual(0, code)
        rows = self.read_prices()
        self.assertEqual([
            ("OnDemand", "A1", od, hourly, 0.02),
            ("OnDemand", "U1", od, hourly, 0.0104),               # the first copy stays in its place
            ("OnDemand", "U2", od, "RATE000002", 0.2),            # and its price, not the later 0.1
            ("OnDemand", "F1", od, hourly, 0.012),
            ("OnDemand", "F2", od, hourly, 3.06),
            ("OnDemand", "F3", od, "RATE000001", 0.09),
            ("OnDemand", "F4", od, hourly, 0.5),
        ] + EXPECTED_ROWS[7:], rows)
        self.assertEqual(len(rows), len({row[:4] for row in rows}))            # the key of a price is unique
        self.assertIn("Note: 2 price rows were in more than one region file", output)
        self.assertIn("Warning: 1 of them have another price in a later file", output)
        self.assertIn("11 prices of 7 SKUs", output)

    def test_the_prices_have_the_layout_of_the_earlier_files(self) -> None:
        self.run_main()
        file = pq.ParquetFile(self.out / fetch.PRICES_FILE)
        self.assertEqual([("sku", "string"), ("termType", "string"), ("termKey", "string"), ("priceKey", "string"),
                          ("unit", "string"), ("description", "string"), ("pricePerUnit_USD", "double")],
                         [(f.name, str(f.type)) for f in file.schema_arrow])
        table = file.read()
        self.assertEqual({""}, set(table["unit"].to_pylist()))
        self.assertEqual({""}, set(table["description"].to_pylist()))
        self.assertEqual(11, table.num_rows)
        metadata = {k.decode(): v.decode() for k, v in file.schema_arrow.metadata.items()}
        self.assertEqual(PUBLICATION, metadata["aws_publication_date"])
        self.assertEqual("af-south-1,eu-central-1,us-east-1", metadata["aws_regions"])

    def test_every_row_group_has_the_same_size_whatever_the_size_of_a_region(self) -> None:
        with mock.patch.object(fetch, "ROW_GROUP_SIZE", 2):
            self.assertEqual(0, self.run_main()[0])
        groups = lambda path: [m.row_group(i).num_rows for m in [pq.ParquetFile(path).metadata] for i in range(m.num_row_groups)]
        # 11 rows; the regions bring 1, 4 and 2 OnDemand rows, so a group is filled from two tables and a table makes two groups
        self.assertEqual([2, 2, 2, 2, 2, 1], groups(self.out / fetch.PRICES_FILE))
        self.assertEqual([2, 1], groups(self.out / fetch.PRODUCTS_FILE))
        self.assertEqual(EXPECTED_ROWS, self.read_prices())

    def test_the_products_are_the_instances_of_frankfurt_with_all_their_attributes(self) -> None:
        code, output, _ = self.run_main()
        self.assertEqual(0, code)
        table = pq.read_table(self.out / fetch.PRODUCTS_FILE)
        self.assertEqual(["sku", "productFamily", "servicecode", "regionCode", "instanceType", "vcpu", "gpu"], table.column_names)
        self.assertEqual(["F1", "F2", "F5"], table["sku"].to_pylist())
        self.assertEqual({"Compute Instance"}, set(table["productFamily"].to_pylist()))
        self.assertEqual([None, "1", None], table["gpu"].to_pylist())
        self.assertEqual(["t3.micro", "p3.2xlarge", "m5.large"], table["instanceType"].to_pylist())
        self.assertEqual(["string"] * 7, [str(f.type) for f in table.schema])
        self.assertIn("1 products of eu-central-1 have no price row", output)       # F5 has no term

    # --- the choice of regions --------------------------------------------------------------------------------------

    def test_frankfurt_is_always_added_because_the_products_are_its(self) -> None:
        code, _, _ = self.run_main("--regions", "us-east-1")
        self.assertEqual(0, code)
        self.assertNotIn(self.region_path("af-south-1"), self.server.hits)
        self.assertEqual({"F1", "F2", "F3", "F4", "U1", "U2"}, {row[1] for row in self.read_prices()})
        self.assertEqual(3, pq.read_table(self.out / fetch.PRODUCTS_FILE).num_rows)

    def test_an_unknown_region_is_refused_before_anything_is_downloaded(self) -> None:
        code, _, error = self.run_main("--regions", "us-east-1,xx-nowhere-1")
        self.assertEqual(1, code)
        self.assertIn("xx-nowhere-1", error)
        self.assertEqual(0, sum(n for path, n in self.server.hits.items() if path != fetch.INDEX_PATH))
        self.assertFalse(self.out.exists())

    def test_list_shows_every_region_with_its_size_and_writes_nothing(self) -> None:
        code, output, _ = self.run_main("--list")
        self.assertEqual(0, code)
        for region, body in self.files.items():
            self.assertRegex(output, rf"{region}\s+{len(body) / 1e6:9.1f} MB")
        self.assertIn("GB to download", output)
        self.assertFalse(self.out.exists())

    # --- the files that exist ---------------------------------------------------------------------------------------

    def test_existing_files_are_not_replaced_without_force(self) -> None:
        self.run_main()
        before = (self.out / fetch.PRICES_FILE).read_bytes()
        index_hits = self.server.hits[fetch.INDEX_PATH]
        code, _, error = self.run_main()
        self.assertEqual(1, code)
        self.assertIn("--force", error)
        self.assertEqual(before, (self.out / fetch.PRICES_FILE).read_bytes())
        self.assertEqual(index_hits, self.server.hits[fetch.INDEX_PATH])             # it did not even ask AWS
        self.assertEqual(0, self.run_main("--force")[0])

    def test_no_half_written_file_is_left_in_the_folders_the_engine_reads(self) -> None:
        self.run_main()
        self.assertEqual(["price_pricing_temp.parquet"], sorted(p.name for p in (self.out / "prices").iterdir()))
        self.assertEqual(["price_products_temp.parquet"], sorted(p.name for p in (self.out / "products").iterdir()))

    def test_the_temporary_file_is_hidden_from_the_engine(self) -> None:
        # the Hive connector skips the files that start with a dot, so a running demo never reads a half-written file
        self.assertEqual(".price_pricing_temp.parquet.tmp", fetch._hidden_temp(Path("a") / "price_pricing_temp.parquet").name)

    def test_a_failed_write_keeps_the_old_file_and_leaves_no_temporary_file(self) -> None:
        self.run_main()
        before = (self.out / fetch.PRICES_FILE).read_bytes()
        with mock.patch.object(fetch, "price_table", side_effect=RuntimeError("disk full")):
            with self.assertRaises(RuntimeError):
                self.run_main("--force")
        self.assertEqual(before, (self.out / fetch.PRICES_FILE).read_bytes())
        self.assertEqual(["price_pricing_temp.parquet"], sorted(p.name for p in (self.out / "prices").iterdir()))

    # --- the network ------------------------------------------------------------------------------------------------

    def test_a_cut_connection_and_a_server_error_are_retried(self) -> None:
        path = self.region_path("eu-central-1")
        self.server.faults[path] = ["truncate", "500"]
        code, _, error = self.run_main()
        self.assertEqual(0, code, error)
        self.assertEqual(3, self.server.hits[path])
        self.assertEqual([2, 4], [call.args[0] for call in self.sleep.call_args_list])      # the pause doubles
        self.assertEqual(EXPECTED_ROWS, self.read_prices())

    def test_a_missing_file_is_not_retried_and_stops_the_run(self) -> None:
        path = self.region_path("us-east-1")
        self.server.faults[path] = ["404"] * 5
        code, _, error = self.run_main()
        self.assertEqual(1, code)
        self.assertIn("404", error)
        self.assertEqual(1, self.server.hits[path])
        self.assertFalse((self.out / fetch.PRICES_FILE).exists())
        leftovers = [p.name for p in self.out.rglob("*.part")] if self.out.exists() else []
        self.assertEqual([], leftovers)

    def test_a_file_that_keeps_being_cut_gives_up_after_the_retries(self) -> None:
        path = self.region_path("af-south-1")
        self.server.faults[path] = ["truncate"] * 10
        code, _, error = self.run_main()
        self.assertEqual(1, code)
        self.assertEqual(fetch.RETRIES, self.server.hits[path])
        self.assertIn("failed", error)

    # --- the downloaded files ---------------------------------------------------------------------------------------

    def test_downloads_are_deleted_after_they_are_read(self) -> None:
        listings: list[set[str]] = []
        original = fetch.parse_region

        def spy(region, path, keep_products):
            listings.append({p.name for p in path.parent.glob("*.json")})
            return original(region, path, keep_products)

        with mock.patch.object(fetch, "parse_region", spy):
            self.run_main()
        # while the last region is read, the first one is already gone (the disk holds a few files, not all of them)
        self.assertNotIn("af-south-1.json", listings[-1])
        self.assertEqual([], [p for p in self.out.rglob("*.json")])
        self.assertFalse((self.out / "download").exists())

    def test_kept_downloads_are_reused_by_the_next_run(self) -> None:
        self.run_main("--keep-downloads")
        kept = sorted(p.name for p in (self.out / "download" / VERSION).iterdir())
        self.assertEqual(["af-south-1.json", "eu-central-1.json", "us-east-1.json"], kept)
        hits = {code: self.server.hits[self.region_path(code)] for code in self.files}
        self.assertEqual(0, self.run_main("--keep-downloads", "--force")[0])
        self.assertEqual(hits, {code: self.server.hits[self.region_path(code)] for code in self.files})
        self.assertEqual(EXPECTED_ROWS, self.read_prices())


if __name__ == "__main__":
    unittest.main()
