@echo off
setlocal
rem Starts the pricing (AWS prices) demo: Trino, the GraphQL API and the web UI in Docker, then opens the browser.
rem   start.bat            start, wait until the data is ready, open http://localhost:8180
rem   start.bat --no-open  the same without opening the browser and without pauses
cd /d "%~dp0"
set "NOOPEN="
if /i "%~1"=="--no-open" set "NOOPEN=1"

where docker >nul 2>&1 || (echo Docker is not installed or not in PATH. & goto :fail)
docker info >nul 2>&1 || (echo Docker is not running. Start Docker Desktop and run this file again. & goto :fail)
if not exist "tmp\prices\price_pricing_temp.parquet" (echo The data file is missing: %~dp0tmp\prices\price_pricing_temp.parquet & goto :fail)
if not exist "tmp\products\price_products_temp.parquet" (echo The data file is missing: %~dp0tmp\products\price_products_temp.parquet & goto :fail)
echo Starting the containers (the first run builds the images and takes a few minutes)...
docker compose up -d --build || goto :fail

echo Waiting for the data to be laid out (status: http://localhost:8182/demo/status)...
set /a tries=0
:wait
curl -s -f http://localhost:8182/health/ready >nul 2>&1 && goto :ready
set /a tries+=1
if %tries% geq 120 (echo The demo is not ready after 10 minutes. See: docker compose logs api & goto :fail)
ping -n 6 127.0.0.1 >nul
goto :wait

:ready
echo Ready: http://localhost:8180
if not defined NOOPEN start "" "http://localhost:8180"
exit /b 0

:fail
if not defined NOOPEN pause
exit /b 1
