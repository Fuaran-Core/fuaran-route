# Fuaran.Route

Holds every route an application serves as one table of data: a route and its access requirement are the same row, and
a table in which two rows can match one request is refused before anything is served.

What this is not: this library is not a web server and not a general web framework. It has no model binding, no OpenAPI
description and no arbitrary middleware.

## A table

```fsharp
open Fuaran.Route

type Access =
    | SignedIn
    | Role of string

let limits = { BodyBytes = 0UL; Flood = None; TimeMilliseconds = 5000u }
let everywhere = { SchemaVersions = []; DevelopmentOnly = false }

let get text =
    match Pattern.read text with
    | Ok pattern -> { Methods = Set.singleton Method.Get; Pattern = pattern }
    | Error why -> failwithf "%s: %A" text why

let surface = {
    Rows = [
        { Kind = Kind.Page(get "/orders/{id:integer}")
          Requirement = Requirement.Required SignedIn
          Limits = limits
          Exposure = everywhere }
        { Kind = Kind.Asset(get "/sitemap-{n:integer}.xml")
          Requirement = Requirement.Public "search engines read it"
          Limits = limits
          Exposure = everywhere }
    ]
    ReservedPrefixes = []
}

match Surface.validate RawRows.Refused surface with
| Ok table -> Surface.find table { Method = "GET"; Path = "/orders/7" }   // the first row
| Error refusals -> failwithf "%A" refusals                               // every one, each naming its rows
```

A row has no default requirement, so a route nobody protected does not compile. A route anyone may call says so, and
says why.

## Patterns

| Pattern | Matches |
|---|---|
| `/orders/new` | that path |
| `/orders/{id:integer}` | digits; `identifier` and `text` are the other two types |
| `/sitemap-{n:integer}.xml` | a capture with text around it |
| `/files/{*rest}` | the rest of the path, when there is some |

`/orders/new` and `/orders/{id:identifier}` in one table are refused, because `new` is an identifier. The refusal
carries a request that both rows match. Since no two rows can match one request, the order of the rows means nothing.

A match reads the method and the path as they are given. It decodes nothing, and it never reads a query.

A **fallback** row answers a GET that no other row matched, outside the prefixes the table reserves.

## What is proved

In a valid table at most one row matches a request, and any order of the rows gives the same answers. The overlap check
finds every pair of rows that can match one request, and refuses no other pair. These are theorems about a model in
F\*, and the library is compared with code extracted from that model. [`proofs.json`](proofs.json) says what is proved,
what is tested and what is assumed.

## This version

Which row answers a request. Whether the request may then be served is not decided here yet.

- [`spec/SPECIFICATION.md`](spec/SPECIFICATION.md): the rules, for a host in any language; `corpus/` holds its vectors.
- [`DECISIONS.md`](DECISIONS.md): why the rules are these.
- [`STABILITY.md`](STABILITY.md): the version, and what moves it.

`pwsh ./run.ps1` checks everything. It needs the .NET SDK `global.json` names, and downloads the pinned prover once.

Apache-2.0. See `LICENSE` and `NOTICE`.
