# Invoicing sample

`invoicing.poly` is a domain. The SDK compiles it into an ASP.NET Core Minimal API over SQLite
during `dotnet build`, so editing the model and rebuilding changes the live host. Nothing generated
is committed.

## Run

```bash
dotnet run --project demo/invoicing --urls http://localhost:5201
```

The host creates `invoicing.db` in the directory you run it from. Git ignores `*.db`.

From another terminal:

```bash
curl -X POST localhost:5201/api/customers -H 'Content-Type: application/json' \
  -d '{"Code":"ACME","Name":"Acme","Email":"ap@acme.test","CreditLimit":1000}'

curl -X POST localhost:5201/api/customers/ACME/draftinvoice -H 'Content-Type: application/json' \
  -d '{"Number":"INV-0001","Currency":"EUR"}'

curl -X POST localhost:5201/api/customers/ACME/invoices/INV-0001/addline -H 'Content-Type: application/json' \
  -d '{"Description":"Work","Quantity":4,"UnitPrice":150.25}'

curl -X POST localhost:5201/api/customers/ACME/invoices/INV-0001/issue -H 'Content-Type: application/json' -d '{}'

# Refused: 900 is more than the balance of 601.
curl -i -X POST localhost:5201/api/customers/ACME/invoices/INV-0001/recordpayment -H 'Content-Type: application/json' \
  -d '{"Reference":"W1","Amount":900}'
```

The refusal is `400` with an `application/problem+json` body that names the element that failed:

```json
{"type":"https://tools.ietf.org/html/rfc9110#section-15.5.1","title":"Range","status":400,"detail":"'Balance' must be >= 0.","elementPath":"Invoice.Balance"}
```

## Change a rule

`WithinCreditLimit` in `invoicing.poly` says a total may not exceed the customer's credit limit.
Add a line of `Quantity 2, UnitPrice 600` to a fresh invoice and issue it: `422`, guard `WithinCreditLimit`.

Now edit the rule:

```
WithinCreditLimit: policy { Total <= customer CreditLimit * 1.5 }
```

Rebuild and rerun (`dotnet run --project demo/invoicing ...`). The same issue now returns `200`.

A policy edit like this runs against the existing `invoicing.db`. A change to stored shape does not:
adding a field to an entity makes the host refuse to start against the old database, with a message
saying so. Delete `invoicing.db` to start over.
