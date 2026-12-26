-- The price list of Frankfurt in one row per SKU: the attributes of the product with their numbers cast, and the prices of the
-- main terms next to each other (the hourly price, and for the all-upfront terms the one-off payment). The pivot is done by the
-- term codes of the terms table. It makes the grouping by product attributes possible, which the long table of prices cannot do.
CREATE TABLE IF NOT EXISTS hive.demo.offers AS
SELECT
    p.sku AS sku,
    p.instancetype AS instance_type,
    regexp_extract(p.instancetype, '^([a-z0-9-]+)\.', 1) AS series,
    p.instancefamily AS family,
    p.currentgeneration = 'Yes' AS current_generation,
    TRY_CAST(p.vcpu AS integer) AS vcpu,
    TRY_CAST(regexp_extract(p.memory, '([0-9.]+)', 1) AS double) AS memory_gib,
    p.storage AS storage,
    p.networkperformance AS network,
    p.physicalprocessor AS processor,
    p.processorarchitecture AS architecture,
    p.tenancy AS tenancy,
    p.operatingsystem AS operating_system,
    p.preinstalledsw AS software,
    p.licensemodel AS license_model,
    p.capacitystatus AS capacity_status,
    pr.on_demand AS on_demand,
    pr.std_1y_no_upfront AS std_1y_no_upfront,
    pr.std_3y_no_upfront AS std_3y_no_upfront,
    pr.std_1y_all_upfront AS std_1y_all_upfront,
    pr.std_3y_all_upfront AS std_3y_all_upfront
FROM hive.demo.products p
JOIN (
    SELECT
        sku,
        max(CASE WHEN termkey = 'JRTCKXETXF' AND pricekey = '6YS6EN2CT7' THEN priceperunit_usd END) AS on_demand,
        max(CASE WHEN termkey = '4NA7Y494T4' AND pricekey = '6YS6EN2CT7' THEN priceperunit_usd END) AS std_1y_no_upfront,
        max(CASE WHEN termkey = 'BPH4J8HBKS' AND pricekey = '6YS6EN2CT7' THEN priceperunit_usd END) AS std_3y_no_upfront,
        max(CASE WHEN termkey = '6QCMYABX3D' AND pricekey = '2TG2D8R56U' THEN priceperunit_usd END) AS std_1y_all_upfront,
        max(CASE WHEN termkey = 'NQ3QZPMQV9' AND pricekey = '2TG2D8R56U' THEN priceperunit_usd END) AS std_3y_all_upfront
    FROM hive.demo.prices
    WHERE sku IN (SELECT sku FROM hive.demo.products)
    GROUP BY sku
) pr ON pr.sku = p.sku
