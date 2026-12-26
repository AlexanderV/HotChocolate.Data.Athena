@echo off
setlocal
rem Starts the pricing (AWS prices) demo: gets the data when it is missing, builds the image of Trino with that data in it, then starts Trino, the GraphQL API and the web UI in Docker and opens the browser.
rem   start.bat             get the data if the files are missing, start, wait until the data is ready, open http://localhost:8180
rem   start.bat --no-open   the same without opening the browser and without pauses
rem   start.bat --small     if the data is missing, get only Frankfurt (about a minute) instead of all regions (about 9 GB)
rem   start.bat --refresh   get the data again from AWS (replaces the files), then start
cd /d "%~dp0"
set "NOOPEN="
set "REGIONS=all"
set "REFRESH="
:args
if "%~1"=="" goto :argsdone
if /i "%~1"=="--no-open" set "NOOPEN=1"
if /i "%~1"=="--small" set "REGIONS=eu-central-1"
if /i "%~1"=="--refresh" set "REFRESH=1"
shift
goto :args
:argsdone

rem Step 1, the data: the two parquet files are not in git, they are built from the public AWS price list by tools\fetch_aws_prices.py.
set "NEEDDATA="
if not exist "tmp\prices\price_pricing_temp.parquet" set "NEEDDATA=1"
if not exist "tmp\products\price_products_temp.parquet" set "NEEDDATA=1"
if defined REFRESH set "NEEDDATA=1"
if not defined NEEDDATA goto :havedata
where python >nul 2>&1 || (echo Python is not installed or not in PATH. It is needed to get the data: https://www.python.org/downloads/ & goto :fail)
if not exist "tmp\venv\Scripts\python.exe" (echo Preparing a Python environment in tmp\venv... & python -m venv tmp\venv || goto :fail)
"tmp\venv\Scripts\python.exe" -c "import pyarrow, ijson" >nul 2>&1 || (echo Installing pyarrow and ijson into tmp\venv... & "tmp\venv\Scripts\python.exe" -m pip install --quiet -r tools\requirements.txt || goto :fail)
echo Getting the data from the public AWS price list, regions: %REGIONS%
if /i "%REGIONS%"=="all" echo All regions are about 9 GB to download: about 15 minutes at 10 MB/s, more on a slower connection. For Frankfurt only (about a minute) run: start.bat --small
"tmp\venv\Scripts\python.exe" tools\fetch_aws_prices.py --regions %REGIONS% --force || goto :fail
:havedata

where docker >nul 2>&1 || (echo Docker is not installed or not in PATH. & goto :fail)
docker info >nul 2>&1 || (echo Docker is not running. Start Docker Desktop and run this file again. & goto :fail)
if not exist "tmp\prices\price_pricing_temp.parquet" (echo The data file is missing: %~dp0tmp\prices\price_pricing_temp.parquet & goto :fail)
if not exist "tmp\products\price_products_temp.parquet" (echo The data file is missing: %~dp0tmp\products\price_products_temp.parquet & goto :fail)
echo Building the images and starting the containers. The image of Trino is built with the two data files in it, a new set of files makes a new image (the first run takes a few minutes)...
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
echo The data of the running image:
curl -s http://localhost:8182/demo/status
echo.
if not defined NOOPEN start "" "http://localhost:8180"
exit /b 0

:fail
if not defined NOOPEN pause
exit /b 1
