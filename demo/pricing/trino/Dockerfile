# Trino 435 with the data of the demo inside the image: the two parquet files that start.bat gets from the public AWS price list
# (tools/fetch_aws_prices.py) are copied into /data/prices and /data/products, where the Hive tables of the demo point (see
# backend/Bootstrap). A new set of files makes a new image, so the data of a container never differs from the data the image was built from.
# The build context is demo/pricing (see docker-compose.yml); Dockerfile.dockerignore lets only the two parquet files into it.
FROM trinodb/trino:435

COPY --chown=trino:trino tmp/prices/ /data/prices/
COPY --chown=trino:trino tmp/products/ /data/products/
