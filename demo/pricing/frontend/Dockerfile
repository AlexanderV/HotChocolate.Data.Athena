# Static frontend (no build step) behind nginx; /graphql and /health are proxied to the API container "api:8080".
#   docker build -t athena-demo-frontend .
#   docker run --rm -p 8088:80 --network <network with a container named api> athena-demo-frontend
FROM nginx:alpine

COPY nginx.conf /etc/nginx/conf.d/default.conf

WORKDIR /usr/share/nginx/html
COPY index.html config.js ./
COPY css ./css
COPY js ./js
COPY queries ./queries

EXPOSE 80
