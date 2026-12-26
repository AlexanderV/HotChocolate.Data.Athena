#!/usr/bin/env python3
"""Builds the two parquet files of the pricing demo from the public AWS Price List.

The demo reads two files (see backend/Bootstrap/10-prices.sql and 11-products.sql):

  tmp/prices/price_pricing_temp.parquet      one row per price of one EC2 instance SKU under one term
  tmp/products/price_products_temp.parquet   the attributes of the EC2 instances of one region (eu-central-1)

The source is the bulk Price List of Amazon EC2 that AWS publishes at pricing.us-east-1.amazonaws.com. It is
public: no AWS account, no credentials and no boto3 are needed. One JSON file per region is downloaded (about
9 GB for all regions, 434 MB for Frankfurt), read as a stream and deleted. Every price of the file is written,
whatever the product family, and the products are the instances ("Compute Instance") of Frankfurt. The files are
laid out like the ones the demo was built on (the temporary files of copy_aws_prices.py of the migration tools):
terms of one type are in blocks (all OnDemand rows, then all Reserved rows), 10,000 rows per row group, SNAPPY.
The columns unit and description are written but empty, as the demo expects.

Examples:
  python fetch_aws_prices.py --list                    which regions there are and how big their files are
  python fetch_aws_prices.py --regions eu-central-1    the small data set: only Frankfurt (about 1 minute)
  python fetch_aws_prices.py --force                   all regions, replaces the existing files

Needs: pip install -r requirements.txt (pyarrow and ijson).
"""
from __future__ import annotations

import argparse
import collections
import concurrent.futures
import contextlib
import dataclasses
import http.client
import json
import os
import shutil
import sys
import threading
import time
import urllib.error
import urllib.request
from pathlib import Path

import ijson
import pyarrow as pa
import pyarrow.compute as pc
import pyarrow.parquet as pq

BASE_URL = "https://pricing.us-east-1.amazonaws.com"
INDEX_PATH = "/offers/v1.0/aws/AmazonEC2/current/region_index.json"

# What the demo is built on: all the prices of the EC2 file (any family, any region), but the products of the
# instances of Frankfurt only.
FAMILY = "Compute Instance"
SERVICE = "AmazonEC2"
PRODUCTS_REGION = "eu-central-1"
TERM_TYPES = ("OnDemand", "Reserved")

# 10,000 rows per group is what the earlier files had. A smaller group does not save bytes in the engine
# (a pass over one column of the prices reads about the same), so the demo texts about the scanned bytes hold only for it.
ROW_GROUP_SIZE = 10_000
PRICES_FILE = Path("prices") / "price_pricing_temp.parquet"
PRODUCTS_FILE = Path("products") / "price_products_temp.parquet"

PRICE_SCHEMA = pa.schema([
    ("sku", pa.string()),
    ("termType", pa.string()),
    ("termKey", pa.string()),        # offerTermCode of the term
    ("priceKey", pa.string()),       # the rate code of the price dimension (the last part of its key)
    ("unit", pa.string()),           # kept for the layout of the earlier files, empty
    ("description", pa.string()),    # kept for the layout of the earlier files, empty
    ("pricePerUnit_USD", pa.float64()),
])

USER_AGENT = "aws-price-list-fetch/1.0"
RETRIES = 4
PARALLEL_DOWNLOADS = 3

# Set when a run stops with an error: the downloads that are still going stop at the next chunk.
_cancelled = threading.Event()


class FetchError(Exception):
    """A failure that is reported as one line and exit code 1."""


# ---------------------------------------------------------------------------------------------------------------
# Network

def _open(url: str, method: str = "GET"):
    request = urllib.request.Request(url, method=method, headers={"User-Agent": USER_AGENT})
    return urllib.request.urlopen(request, timeout=60)


def _retryable(error: Exception) -> bool:
    if isinstance(error, urllib.error.HTTPError):
        return error.code >= 500 or error.code == 429
    return isinstance(error, (OSError, http.client.HTTPException))


def _with_retries(action, what: str):
    for attempt in range(1, RETRIES + 1):
        try:
            return action()
        except (OSError, http.client.HTTPException) as error:
            if isinstance(error, urllib.error.HTTPError):
                error.close()          # the answer of the server stays open until it is closed
            if attempt == RETRIES or not _retryable(error) or _cancelled.is_set():
                raise FetchError(f"{what} failed: {error}") from error
            time.sleep(2 ** attempt)


def fetch_bytes(url: str) -> bytes:
    def action():
        with _open(url) as response:
            return response.read()
    return _with_retries(action, f"reading {url}")


def head_size(url: str) -> int | None:
    try:
        with _open(url, "HEAD") as response:
            length = response.headers.get("Content-Length")
            return int(length) if length is not None else None
    except (OSError, http.client.HTTPException, ValueError):
        return None


def download(url: str, destination: Path) -> tuple[Path, float]:
    """Downloads url to destination (a file that exists is a finished earlier download) and returns the seconds taken.

    The body is written to a .part file and renamed after its size is checked against Content-Length: a connection
    that is closed early does not raise by itself, and a truncated file would be read as if it were complete.
    """
    if destination.exists():
        return destination, 0.0
    destination.parent.mkdir(parents=True, exist_ok=True)
    part = destination.with_name(destination.name + ".part")
    started = time.monotonic()

    def action():
        with _open(url) as response, open(part, "wb") as out:
            expected = response.headers.get("Content-Length")
            received = 0
            while chunk := response.read(1 << 20):
                if _cancelled.is_set():
                    raise FetchError("cancelled")
                out.write(chunk)
                received += len(chunk)
        if expected is not None and received != int(expected):
            raise http.client.IncompleteRead(b"", int(expected) - received)

    try:
        _with_retries(action, f"downloading {url}")
        os.replace(part, destination)
    finally:
        part.unlink(missing_ok=True)
    return destination, time.monotonic() - started


# ---------------------------------------------------------------------------------------------------------------
# Reading one region file

@dataclasses.dataclass
class RegionData:
    region: str
    skus: int                            # the SKUs of the file that have a price
    products: list[dict]                 # the instances of PRODUCTS_REGION, only when asked for
    prices: dict[str, pa.Table]          # term type -> sku, termKey, priceKey, pricePerUnit_USD
    priced_skus: set[str]                # the SKUs that got a price row, only when the products are asked for
    without_usd: int                     # price dimensions that have no price in USD (not written)


def parse_region(region: str, path: Path, keep_products: bool) -> RegionData:
    """Reads the file as a stream: the products when they are asked for, then each term type.

    The terms are read by one term type at a time (terms.OnDemand, terms.Reserved) so that only one SKU with its
    terms is in memory, not a whole term type of the region. Every price is kept: the filter by the family is for
    the products only, as in the file the demo was built on.
    """
    products: list[dict] = []
    seen: set[str] = set()
    priced: set[str] = set()
    without_usd = 0
    prices: dict[str, pa.Table] = {}
    with open(path, "rb") as source:
        if keep_products:
            for sku, product in ijson.kvitems(source, "products"):
                attributes = product.get("attributes") or {}
                if (product.get("productFamily") == FAMILY and attributes.get("servicecode") == SERVICE
                        and attributes.get("regionCode") == PRODUCTS_REGION):
                    products.append(product)
        for term_type in TERM_TYPES:
            source.seek(0)
            skus: list[str] = []
            term_keys: list[str] = []
            price_keys: list[str] = []
            amounts: list[float] = []
            for sku, offers in ijson.kvitems(source, f"terms.{term_type}"):
                for offer_key, offer in offers.items():
                    term_key = offer.get("offerTermCode") or offer_key.rpartition(".")[2]
                    for dimension_key, dimension in (offer.get("priceDimensions") or {}).items():
                        usd = (dimension.get("pricePerUnit") or {}).get("USD")
                        if usd in (None, ""):
                            without_usd += 1
                            continue
                        skus.append(sku)
                        term_keys.append(term_key)
                        price_keys.append(dimension_key.rpartition(".")[2])
                        amounts.append(float(usd))
                        seen.add(sku)
                        if keep_products:
                            priced.add(sku)
            prices[term_type] = pa.table({
                "sku": pa.array(skus, pa.string()),
                "termKey": pa.array(term_keys, pa.string()),
                "priceKey": pa.array(price_keys, pa.string()),
                "pricePerUnit_USD": pa.array(amounts, pa.float64()),
            })
    return RegionData(region, len(seen), products, prices, priced, without_usd)


# ---------------------------------------------------------------------------------------------------------------
# Writing

def price_table(term_type: str, rows: pa.Table) -> pa.Table:
    count = rows.num_rows
    return pa.table({
        "sku": rows["sku"],
        "termType": pa.repeat(term_type, count),
        "termKey": rows["termKey"],
        "priceKey": rows["priceKey"],
        "unit": pa.repeat("", count),
        "description": pa.repeat("", count),
        "pricePerUnit_USD": rows["pricePerUnit_USD"],
    }, schema=PRICE_SCHEMA)


def unique_prices(tables: list[pa.Table]) -> tuple[pa.Table, int, int]:
    """The tables of one term type as one table with every (sku, termKey, priceKey) once; the first of the repeated rows stays in its place.

    The files of the regions overlap a little: a SKU can be in more than one of them. The demo declares the four columns of a price
    (the term type with the three of these) its key, and the pages by cursor rely on it, so a repeated row is written once.
    Returns the table, the number of rows left out and how many of the kept rows had another price in a later file (the first stays).
    """
    combined = pa.concat_tables(tables)
    if combined.num_rows == 0:
        return combined, 0, 0
    keyed = combined.append_column("row", pa.array(range(combined.num_rows), pa.int64()))
    groups = keyed.group_by(["sku", "termKey", "priceKey"], use_threads=False).aggregate(
        [("row", "min"), ("pricePerUnit_USD", "min"), ("pricePerUnit_USD", "max")])
    dropped = combined.num_rows - groups.num_rows
    if dropped == 0:
        return combined, 0, 0
    differ = pc.not_equal(groups["pricePerUnit_USD_min"], groups["pricePerUnit_USD_max"])
    conflicts = pc.sum(pc.cast(differ, pa.int64())).as_py() or 0
    first = groups["row_min"]
    return combined.take(pc.take(first, pc.sort_indices(first))), dropped, conflicts


def products_table(products: list[dict]) -> pa.Table:
    """One column per attribute that any product has (in the order they were met), sku and productFamily first."""
    names = ["sku", "productFamily"]
    known = set(names)
    for product in products:
        for name in product.get("attributes") or {}:
            if name not in known:
                known.add(name)
                names.append(name)
    columns: dict[str, list] = {name: [] for name in names}
    for product in products:
        attributes = product.get("attributes") or {}
        for name in names:
            value = product.get(name) if name in ("sku", "productFamily") else attributes.get(name)
            columns[name].append(None if value is None else str(value))
    return pa.table({name: pa.array(values, pa.string()) for name, values in columns.items()})


class RowGroupWriter:
    """Writes row groups of exactly `size` rows (the last one may be smaller), whatever the size of the tables added."""

    def __init__(self, path: Path, schema: pa.Schema, size: int):
        self._writer = pq.ParquetWriter(path, schema, compression="snappy")
        self._size = size
        self._pending: pa.Table | None = None
        self.rows = 0

    def add(self, table: pa.Table) -> None:
        self.rows += table.num_rows
        self._pending = table if self._pending is None else pa.concat_tables([self._pending, table])
        full = self._pending.num_rows // self._size * self._size
        if full:
            self._writer.write_table(self._pending.slice(0, full), row_group_size=self._size)
            self._pending = self._pending.slice(full)

    def close(self) -> None:
        if self._pending is not None and self._pending.num_rows:
            self._writer.write_table(self._pending, row_group_size=self._size)
        self._writer.close()


def _hidden_temp(path: Path) -> Path:
    # A file that starts with a dot is skipped by the Hive connector, so a running demo never reads a half-written one.
    return path.with_name("." + path.name + ".tmp")


def write_atomically(path: Path, write) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    temp = _hidden_temp(path)
    try:
        write(temp)
        try:
            os.replace(temp, path)
        except PermissionError as error:
            raise FetchError(f"cannot replace {path}: another program holds it open. Close it and run again") from error
    finally:
        temp.unlink(missing_ok=True)


# ---------------------------------------------------------------------------------------------------------------
# The run

def region_urls(index: dict, base_url: str) -> dict[str, str]:
    return {code: base_url + entry["currentVersionUrl"] for code, entry in sorted(index["regions"].items())}


def choose_regions(requested: str, available: dict[str, str]) -> list[str]:
    if requested.strip().lower() == "all":
        return sorted(available)
    wanted = [code.strip() for code in requested.split(",") if code.strip()]
    unknown = [code for code in wanted if code not in available]
    if unknown:
        raise FetchError(f"unknown region(s): {', '.join(unknown)}. Run with --list to see the regions")
    # The prices of the products region are always needed: every product of the demo has to have a price.
    return sorted(set(wanted) | {PRODUCTS_REGION})


def list_regions(urls: dict[str, str], publication: str) -> None:
    print(f"Amazon EC2 price list published {publication}, {len(urls)} regions")
    total = 0
    for code, url in urls.items():
        size = head_size(url)
        total += size or 0
        print(f"  {code:26} {'?' if size is None else f'{size / 1e6:9.1f} MB'}")
    print(f"  {'all regions':26} {total / 1e9:9.2f} GB to download")


def fetch_in_order(regions: list[str], urls: dict[str, str], cache: Path):
    """Yields (region, path, seconds) in order while the next files are being downloaded in the background."""
    pool = concurrent.futures.ThreadPoolExecutor(max_workers=PARALLEL_DOWNLOADS)
    pending: collections.deque = collections.deque()
    todo = iter(regions)

    def submit_next() -> None:
        region = next(todo, None)
        if region is not None:
            pending.append((region, pool.submit(download, urls[region], cache / f"{region}.json")))

    try:
        for _ in range(PARALLEL_DOWNLOADS):
            submit_next()
        while pending:
            region, future = pending.popleft()
            path, seconds = future.result()
            submit_next()
            yield region, path, seconds
    finally:
        _cancelled.set()
        pool.shutdown(wait=True, cancel_futures=True)


def run(args: argparse.Namespace) -> int:
    _cancelled.clear()
    out = Path(args.out)
    prices_path = out / PRICES_FILE
    products_path = out / PRODUCTS_FILE
    existing = [p for p in (prices_path, products_path) if p.exists()]
    if existing and not args.force and not args.list:
        raise FetchError("already exists: " + ", ".join(str(p) for p in existing) + ". Run with --force to replace the files")

    base_url = args.base_url.rstrip("/")
    index = _with_retries(lambda: json.loads(fetch_bytes(base_url + INDEX_PATH)), "reading the region index")
    urls = region_urls(index, base_url)
    publication = index.get("publicationDate", "?")
    if args.list:
        list_regions(urls, publication)
        return 0

    regions = choose_regions(args.regions, urls)
    # The version is in the url of every file, so a new publication never reuses the files of an older one.
    version = urls[regions[0]].split("/")[-3]          # .../AmazonEC2/<version>/<region>/index.json
    cache = Path(args.cache_dir) if args.cache_dir else out / "download" / version
    print(f"Amazon EC2 price list published {publication}: {len(regions)} region(s), the products of {PRODUCTS_REGION}")

    by_term: dict[str, list[pa.Table]] = {t: [] for t in TERM_TYPES}
    products: list[dict] = []
    priced: set[str] = set()
    totals = collections.Counter()
    started = time.monotonic()
    with contextlib.closing(fetch_in_order(regions, urls, cache)) as fetched:
        for number, (region, path, seconds) in enumerate(fetched, 1):
            parse_started = time.monotonic()
            data = parse_region(region, path, keep_products=region == PRODUCTS_REGION)
            rows = sum(table.num_rows for table in data.prices.values())
            for term_type, table in data.prices.items():
                by_term[term_type].append(table)
            if region == PRODUCTS_REGION:
                products, priced = data.products, data.priced_skus
            totals["without_usd"] += data.without_usd
            size = path.stat().st_size
            if not args.keep_downloads:
                path.unlink()
            print(f"[{number:3}/{len(regions)}] {region:26} {size / 1e6:8.1f} MB, downloaded in {seconds:5.1f} s, "
                  f"read in {time.monotonic() - parse_started:5.1f} s: {data.skus:8,} SKUs, {rows:9,} prices")
    if not args.keep_downloads:
        shutil.rmtree(cache, ignore_errors=True)
        try:
            cache.parent.rmdir()          # the folder of the versions, when it is empty now
        except OSError:
            pass

    metadata = {
        "aws_offer": "AmazonEC2",
        "aws_publication_date": str(publication),
        "aws_product_family": FAMILY,
        "aws_regions": ",".join(regions),
        "generated_by": "fetch_aws_prices.py",
    }

    def write_prices(target: Path) -> None:
        writer = RowGroupWriter(target, PRICE_SCHEMA.with_metadata(metadata), ROW_GROUP_SIZE)
        sku_columns: list[pa.Array] = []
        try:
            for term_type in TERM_TYPES:         # one block per term type, as in the earlier files
                table, dropped, conflicts = unique_prices(by_term[term_type])
                by_term[term_type] = []          # the rows are in `table` now
                totals["repeated"] += dropped
                totals["conflicts"] += conflicts
                sku_columns.extend(table["sku"].chunks)
                writer.add(price_table(term_type, table))
        finally:
            writer.close()
        totals["price_rows"] = writer.rows
        totals["skus"] = pc.count_distinct(pa.chunked_array(sku_columns, pa.string())).as_py()

    def write_products(target: Path) -> None:
        table = products_table(products)
        pq.write_table(table.replace_schema_metadata(metadata), target, row_group_size=ROW_GROUP_SIZE, compression="snappy")

    write_atomically(prices_path, write_prices)
    write_atomically(products_path, write_products)

    skus_without_price = [p["sku"] for p in products if p["sku"] not in priced]
    print(f"Written in {time.monotonic() - started:.0f} s:")
    print(f"  {prices_path}: {totals['price_rows']:,} prices of {totals['skus']:,} SKUs, {prices_path.stat().st_size / 1e6:.1f} MB")
    print(f"  {products_path}: {len(products):,} products of {PRODUCTS_REGION}, {products_path.stat().st_size / 1e6:.1f} MB")
    if totals["without_usd"]:
        print(f"Note: {totals['without_usd']:,} price dimensions have no price in USD and were left out.")
    if totals["repeated"]:
        print(f"Note: {totals['repeated']:,} price rows were in more than one region file (the same SKU, term and price code); each is written once.")
    if totals["conflicts"]:
        print(f"Warning: {totals['conflicts']:,} of them have another price in a later file; the price of the first file is kept.")
    if skus_without_price:
        print(f"Warning: {len(skus_without_price):,} products of {PRODUCTS_REGION} have no price row; the demo texts say every product has one.")
    return 0


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Builds the parquet files of the pricing demo from the public AWS Price List of EC2.")
    parser.add_argument("--out", default=str(Path(__file__).resolve().parent.parent / "tmp"),
                        help="the folder with prices/ and products/ (default: ../tmp next to this script)")
    parser.add_argument("--regions", default="all",
                        help="comma-separated region codes or 'all' (default). eu-central-1 is always included: the products are its")
    parser.add_argument("--list", action="store_true", help="list the regions with the sizes of their files and exit")
    parser.add_argument("--force", action="store_true", help="replace the files if they exist")
    parser.add_argument("--keep-downloads", action="store_true", help="keep the downloaded JSON files (next to the output, in download/) and reuse them")
    parser.add_argument("--cache-dir", default=None, help="where the JSON files are downloaded (default: <out>/download/<version>)")
    parser.add_argument("--base-url", default=BASE_URL, help=argparse.SUPPRESS)
    return parser


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        return run(args)
    except FetchError as error:
        print(f"error: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
