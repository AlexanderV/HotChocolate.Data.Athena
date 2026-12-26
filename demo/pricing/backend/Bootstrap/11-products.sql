-- The products of the price list that the second file (price_products_temp.parquet) holds: the EC2 instances of one region,
-- eu-central-1 (Frankfurt). The prices table has the prices of many regions, so most of its SKUs have no row here.
CREATE TABLE IF NOT EXISTS hive.demo.products (
    "sku" varchar,
    "location" varchar,
    "regioncode" varchar,
    "instancetype" varchar,
    "instancefamily" varchar,
    "currentgeneration" varchar,
    "vcpu" varchar,
    "memory" varchar,
    "storage" varchar,
    "networkperformance" varchar,
    "physicalprocessor" varchar,
    "clockspeed" varchar,
    "processorarchitecture" varchar,
    "gpu" varchar,
    "tenancy" varchar,
    "operatingsystem" varchar,
    "licensemodel" varchar,
    "preinstalledsw" varchar,
    "capacitystatus" varchar,
    "usagetype" varchar,
    "operation" varchar
)
WITH (
    external_location = 'file:///data/products',
    format = 'PARQUET'
)
