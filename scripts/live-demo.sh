#!/usr/bin/env bash
# Compile demo/invoicing/invoicing.poly to a runnable host, start it, and walk one invoice:
# create a customer, draft an invoice, add a line, issue it, then show one refused payment.
# Usage: scripts/live-demo.sh
set -euo pipefail
cd "$(dirname "$0")/.."
[ $# -eq 0 ] || { echo "usage: scripts/live-demo.sh (takes no arguments; it walks demo/invoicing)" >&2; exit 1; }

POLY="demo/invoicing/invoicing.poly"

OUT="${TMPDIR:-/tmp}/poly-live-demo"
rm -rf "$OUT"
mkdir -p "$OUT"

echo "== compile $POLY =="
dotnet run --project src/Poly/Poly.csproj -c Release -- build "$POLY" --out "$OUT"

PROGRAM="$(find "$OUT" -name Program.cs -print -quit)"
[ -n "$PROGRAM" ] || { echo "no host written: $POLY must declare 'uses http' and 'uses sqlite'" >&2; exit 1; }
HOST="$(dirname "$PROGRAM")"

cat > "$HOST/Demo.csproj" <<'EOF'
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <NoWarn>$(NoWarn);CS8618</NoWarn>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.EntityFrameworkCore.Sqlite" Version="11.0.0" />
    <!-- NU1903 GHSA-2m69-gcr7-jv3q: transitive 2.1.11 is vulnerable; pin past audit. -->
    <PackageReference Include="SQLitePCLRaw.lib.e_sqlite3" Version="2.1.13" />
  </ItemGroup>
</Project>
EOF

echo "== build host =="
dotnet build "$HOST/Demo.csproj" --nologo -v q

PORT="${PORT:-5201}"
URL="http://127.0.0.1:${PORT}"

echo "== run + walk =="
dotnet run --project "$HOST/Demo.csproj" --no-build --urls "$URL" >"$OUT/server.log" 2>&1 &
PID=$!
cleanup() { kill "$PID" 2>/dev/null || true; wait "$PID" 2>/dev/null || true; }
trap cleanup EXIT

for i in $(seq 1 40); do
  if curl -sf "$URL/api/customers" >/dev/null 2>&1; then
    break
  fi
  sleep 0.25
done

JSON='Content-Type: application/json'

curl -sf -X POST "$URL/api/customers" -H "$JSON" \
  -d '{"Code":"ACME","Name":"Acme","Email":"ap@acme.test","CreditLimit":1000}' | tee "$OUT/customer.json"
echo
curl -sf -X POST "$URL/api/customers/ACME/draftinvoice" -H "$JSON" \
  -d '{"Number":"INV-0001","Currency":"EUR"}' | tee "$OUT/draft.json"
echo
curl -sf -X POST "$URL/api/customers/ACME/invoices/INV-0001/addline" -H "$JSON" \
  -d '{"Description":"Work","Quantity":4,"UnitPrice":150.25}' | tee "$OUT/addline.json"
echo
curl -sf -X POST "$URL/api/customers/ACME/invoices/INV-0001/issue" -H "$JSON" -d '{}' | tee "$OUT/issue.json"
echo

# Refused on purpose: 900 against a balance of 601. The answer is a ProblemDetails body, status 400.
curl -s -w '\nHTTP %{http_code}\n' -X POST "$URL/api/customers/ACME/invoices/INV-0001/recordpayment" -H "$JSON" \
  -d '{"Reference":"W1","Amount":900}' | tee "$OUT/refused.txt"
grep -q '"elementPath":"Invoice.Balance"' "$OUT/refused.txt"

curl -sf "$URL/api/customers/ACME/invoices/INV-0001" | tee "$OUT/get.json"
echo
grep -q '"balance":601' "$OUT/get.json"

echo "== live demo OK =="
