-- The price list of AWS (the file price_pricing_temp.parquet): one row is one price of one SKU under one term.
-- The columns unit and description are in the file but empty in every row, so the table does not declare them.
CREATE TABLE IF NOT EXISTS hive.demo.prices (
    "sku" varchar,
    "termtype" varchar,
    "termkey" varchar,
    "pricekey" varchar,
    "priceperunit_usd" double
)
WITH (
    external_location = 'file:///data/prices',
    format = 'PARQUET'
)
