# Poly Demo

The demos are generated HTTP hosts, not hand-written ones.

## Invoicing sample

[`invoicing/`](invoicing/README.md) is a `.poly` domain that the SDK compiles into a Minimal API
on each build. Edit `invoicing/invoicing.poly`, rebuild, and the live host changes.

## Scripts

```bash
scripts/live-demo.sh
```

Compiles `demo/invoicing/invoicing.poly` to a host in a temporary directory, starts it on port 5201,
and walks one invoice: create a customer, draft an invoice, add a line, issue it, then show one
refused payment. It takes no arguments.

```bash
scripts/serve-poly.sh path/to/domain.poly [--port 5201] [--out DIR]
```

Compiles a domain and runs its host in the foreground until Ctrl-C. The host and its project are
written to `DIR/<DomainName>/`, and `demo.http` there has sample requests. A host is written only when
the document declares `uses http` and a storage library (`uses sqlite`, `uses sqlserver` or
`uses persistence`); otherwise the script exits 1 with a message saying so.
Sample bodies can violate constraints, so use values the domain accepts.

## Other files

`live/domain.poly` is the working document for a live MCP pairing session: apply it in a session.
It declares neither `uses http` nor `uses sqlite`, so `scripts/serve-poly.sh` cannot host it.

The library host is `src/Poly.RestApi/`, generated from its `library.poly`. The steps to regenerate it
are in the comment above `LibraryDemo_DslCompilerOutput_MatchesCheckedInDemo` in
`src/Poly.Tests/DomainModeling/Compile/EmitGoldenTests.cs`, and that test fails when the checked-in
files drift from compiler output.
