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

## Deciding a request

A request is decided in two steps. `Decision.head` reads the request and nothing else: it refuses a target that two
readers could take for two paths, a host the application did not declare, a method or a body the row does not take,
and headers past the limit. `Decision.admit` then asks the functions the application supplies.

```fsharp
let rules =
    let limit = { Fields = 64u; Characters = 8192u }

    { Hosts = [ "app.example" ]
      Headers = { Api = limit; Page = limit; Asset = limit; Inbound = limit }
      DevelopmentBuild = false }

let stages = {
    Identify = fun request -> sessions.Read request              // a principal, nobody, or a bad credential
    IsCrossSite = fun request -> async.Return(origins.IsForeign request)
    Narrow = fun user row -> grants.ScopeOn(user, row)           // within what the user is granted
    Admit = fun user scope access -> async.Return(admits user scope access)
    IsWithinFloodLimit = fun _ caller row limit -> counters.Count(caller, row, limit)
}

let showOrder = RouteHandler(fun admission -> orders.Show(admission.Caller, admission.Matched.Captures))

async {
    match! Decision.decide rules table stages request with
    | Verdict.Serve admission -> return! showOrder.Invoke admission
    | Verdict.NeedsApproval approval -> return! askSomeone approval
    | Verdict.Refused refused -> return answer refused.Told       // `refused.Reason` is for the log
}
```

The application says what each function answers. It does not say when it is asked: identify, the cross-site check,
narrow, admit, the flood limit, and nothing after a refusal. A handler takes an `Admission`, and only the admission
step makes one, so a handler cannot be called for a request that nobody decided.

A bad credential, such as a session that has ended, is refused by a row that needs somebody. A public row serves the
request as an anonymous caller's, so the sign-in page still opens. The handler there cannot tell a bad credential
from none. A host that wants to act on one notes it in its own `Identify`. `Fuaran.Route.Identity`, below, clears the
cookie of a session that has ended in this way.

A captured value is the path's own text and is not decoded. The specification says what it may still hold.

## Serving a request

`Serve.request` does the rest: it decides, runs the handler of the row, and answers one response for a server to write.

```fsharp
let showOrder: RowHandler<_, _, _> =
    fun admission body -> async {
        let! page = orders.Page(admission.Caller, admission.Matched.Captures)

        return
            { Status = 200
              Headers = [ { Field = "Content-Type"; Content = "text/html; charset=utf-8" } ]
              Body = ResponseBody.Whole page }
    }

let bindings = [
    RowBinding.create HandlerForm.Typed (Kind.Page(get "/orders/{id:integer}")) showOrder
    RowBinding.create HandlerForm.Raw (Kind.Asset(get "/sitemap-{n:integer}.xml")) sitemap
]

let host = {
    Rules = rules
    Stages = stages
    AskApproval = fun approval -> askSomeone approval            // the response while somebody is asked
    Record = fun record -> log.Write record                      // once for each request
    Failed = fun error -> log.WriteError error                   // what a handler or a stage raised
    Time = TimeProvider.System
}

match ServedSurface.bind table bindings with
| Ok served -> server.Run(fun request -> Serve.request host served request)
| Error faults -> failwithf "%A" faults                          // a row with no handler, a handler with no row
```

The row's limits are kept for the handler. The body it reads is counted, and the piece that goes past the limit is not
handed on: the request is refused, whatever the handler then answers. When the row's time is over the request is
refused at that moment, though the handler may still run. A handler that raises is refused as a failure, and the client
is not told what was raised.

The binding of an inbound row has a function that verifies the exact bytes of the body before the handler sees them.

## On Kestrel

A second package, `Fuaran.Route.AspNetCore`, puts a served table on Kestrel.

```fsharp
open Fuaran.Route.AspNetCore

let builder = WebApplication.CreateBuilder()

// The proxies that may say who a request is from. Behind a proxy there is no start without them.
builder.Services.Configure<ForwardedHeadersOptions>(fun (options: ForwardedHeadersOptions) ->
    options.ForwardedHeaders <- ForwardedHeaders.XForwardedFor ||| ForwardedHeaders.XForwardedProto
    options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse "10.1.0.0/16"))
|> ignore

builder.Services.AddResponseCompression() |> ignore

let app = builder.Build()
let streams = StreamMemory 10000                                 // how many closed keys it remembers

app.UseForwardedHeaders() |> ignore
app.UseResponseCompression() |> ignore                           // what stands in front runs first

app
|> Adapter.mount
    { Posture = Posture.Production Front.Proxy
      Limits = ServerLimits.standard
      Streams = streams.Register
      StreamKey = fun _ user -> user |> Option.map _.Session }   // what a pushed response is closed by
    host
    served

app.Run()
```

The table decides on the target as the server received it, before anything was decoded. The mount is the end of the
pipeline: a request that no row answers is given the library's refusal, and nothing added after it runs.

An application whose clients connect to it directly says `Posture.Production Front.NoProxy`, and names no range. It then does
not start if `ForwardedHeadersOptions` say to read any forwarded header, since a client could send one and say who it is.
Options handed straight to `UseForwardedHeaders` are not seen by either check.

An application that must not start raises `StartRefusedException` with every reason: another server than Kestrel, a runtime
older than 10.0.16, no trusted proxy where there is a proxy, forwarded headers where there is none, or a limit of the server
below what the head rules allow.

`streams.Register.Close session` ends every pushed response of a session. A stream whose session was closed while its request
was on its way is not opened. A function that pushes is run only once its response has been begun, so it opens what it needs
itself: what a handler left open for it would stay open where it is not run.

## Signed in by a session

A third package, `Fuaran.Route.Identity`, fills the identify stage and the register of streams from the sessions of
`Fuaran.Identity`. Nobody else needs it, and the other packages do not know of it.

```fsharp
open Fuaran.Identity
open Fuaran.Identity.AspNetCore
open Fuaran.Route.Identity

let sessions =
    builder.Services
    |> Sessions.add
        { Identity =
            { AdapterConfig.defaults with
                Store = Some sessionStore
                SignIn = Some { Issuer = "https://app.example"; CallbackPath = "/signed-in" } }
          Principal = fun subject -> subject.Id
          SweepEvery = TimeSpan.FromMinutes 1.                   // well below the idle limit
          Failed = fun error -> log.WriteError error             // what a sweep raised
          Time = TimeProvider.System }

let app = builder.Build()

app
|> Adapter.mount
    { Posture = Posture.Production Front.Proxy
      Limits = ServerLimits.standard
      Streams = sessions.Streams
      StreamKey = sessions.StreamKey }
    { host with Stages = { stages with Identify = sessions.Identify } }
    (bind app)                                                   // the table with its handlers, two of which are below
```

- A session that somebody signed in to is its principal's. A visitor's session and no session are anonymous. Any other is a
  bad credential, and the response clears its cookie, whatever it answers.
- Whatever ends a session in this process closes its streams: a sign-out, a revocation, the sign-in that replaces it, or
  its time. The package runs the sweep that the last needs.
- The options of `Fuaran.Identity` are given here and nowhere else. An application that also calls
  `AddFuaranIdentitySessions` does not start. `UseFuaranIdentitySessions` is not called: the table says who may reach what,
  and the path rules of those options have no effect.

Two handlers are the application's: one signs in whoever its sign-in page has verified, and one signs out. The identity
library reads and sets a cookie on an `HttpContext`. A handler has none, and is given one made for the purpose:

```fsharp
/// Let the identity library act on the session of a request, and answer the lines that set or clear its cookie.
let onSession (app: WebApplication) (act: HttpContext -> Task) (admission: Admission<_, _, _>) = async {
    let context = DefaultHttpContext(RequestServices = app.Services)

    context.Request.Headers.Cookie <-
        StringValues [|
            for line in admission.Matched.Request.Headers do
                if line.Field.Equals("Cookie", StringComparison.OrdinalIgnoreCase) then line.Content |]

    do! act context |> Async.AwaitTask
    return [ for line in context.Response.Headers.SetCookie -> { Field = "Set-Cookie"; Content = line } ]
}

let goTo path cookies =
    { Status = 303; Headers = { Field = "Location"; Content = path } :: cookies; Body = ResponseBody.Whole ReadOnlyMemory.Empty }

let signIn app : RowHandler<_, _, _> =
    fun admission body -> async {
        match! verify body with                                  // a `Subject`, once the application is sure of it
        | None -> return goTo "/sign-in" []
        | Some subject ->
            let act context = SessionAdapter.signIn subject (SessionMethod.Custom "password") context :> Task
            let! cookies = onSession app act admission
            return goTo "/" cookies
    }

let signOut app : RowHandler<_, _, _> =
    fun admission _ -> async {
        let! cookies = onSession app SessionAdapter.signOut admission
        return goTo "/" cookies
    }
```

- Each is a row that takes POST, so that the cross-site check is made. `IsCrossSite` is the application's.
- **The key of a stream is the session's credential.** It belongs in no log.
- An `Authorization` line is not read. An application that takes one too wraps `Identify`, and asks `sessions.Identify` where
  there is no such line.
- A stream that a visitor opened is under no key, and stays open as nobody's when the visitor signs in. The page opens it
  again after a sign-in.
- A sign-in ends the session it replaces, a visitor's too. A request that the same browser sent just before it, with a cookie
  that was good then, can be read just after it. The answer to that request clears the new cookie, and the user signs in again.
- **With more than one process over one store, a sign-out can be undone.** `Fuaran.Identity` 0.1.0 writes a session back with no
  condition. A request, or a sweep, that is in flight in one process can so bring back a session that another has just ended.
- One lock covers the store calls of every session in a process, so a slow store makes every caller wait.
- A response that clears the cookie says `Cache-Control: no-store`, in the place of what the handler said. A header line that
  is for one cache alone, such as `CDN-Cache-Control`, is left as the handler gave it.

## In a test

A fourth package, `Fuaran.Route.Testing`, is **for tests**. It is a transport of `Fuaran.Transport` that serves a table in
process, with no socket and no port. A client library that is written against `IHttpTransport` then calls the same decision
and the same handlers as a served request.

```fsharp
open Fuaran.Route
open Fuaran.Route.Testing
open Fuaran.Transport

let ann = { Principal = "ann"; Scope = "own orders"; Admit = fun _ -> Admittance.Admitted }
let stages = TestStages.ofTable [ "Bearer ann-1", ann ]          // each caller, by its `Authorization` line

let transport =
    Loopback.transport (Loopback.toHost "app.example") (TestHost.create "app.example" stages) served

let statusOf headers = async {
    let! answer = transport.Send(HttpRequest.get "/orders/7" headers)
    return answer.StatusCode
}

let admitted = statusOf [ "Authorization", "Bearer ann-1" ] |> Async.RunSynchronously   // 200
let nobody = statusOf [] |> Async.RunSynchronously                                      // 401
```

`served` is what `ServedSurface.bind` answered. A test of an application's own access gives the application's `ServeHost` in
place of `TestHost.create`.

- `ManualTime` is a clock that a test moves: `{ host with Time = clock }`, and then `clock.Advance`.
- A pushed response is read as it is pushed. One piece waits for the reader, and the next push is held. A client that
  abandons the stream or cancels the call has left, and the push is told so.
- `LoopbackOptions.AsSent` changes a request as it is sent, for what a client's request cannot say.

The loopback decides nothing, and it is no web server: what Kestrel refuses before the table is asked is not refused here.

## A call sent again

A client that lost a reply sends its call again, with the key it gave the call the first time. The application keeps a
record under the caller and the key, and the handler runs once.

```fsharp
// A key only counts for a caller somebody identified: `ReplayScope.ofCaller` and `ReplayKey.read` answer options.
let id = { Scope = scope; Key = key }

let call = {
    Digest = ReplayDigest.compute "orders.place" canonicalArguments
    WhileInFlight = ReplayInFlight.Refuse                        // or be told to wait, and begin again later
    AttemptTime = TimeSpan.FromMinutes 1.                        // more than the handler can take
    WhenOverdue = ReplayOverdue.OutcomeUnknown(TimeSpan.FromDays 1.)   // or RunAgain
}

async {
    match! store.Begin id call DateTimeOffset.UtcNow with
    | ReplayOutcome.Run attempt ->
        let! reply = placeOrder.Invoke admission
        let! _ = store.Complete id attempt reply (TimeSpan.FromDays 1.) DateTimeOffset.UtcNow
        return Ok reply
    | ReplayOutcome.Reply reply -> return Ok reply               // what the first attempt answered
    | other -> return Error other                                // in flight, unknown, or the key of another call
}
```

`store` is a `ReplayStore`, three functions an application writes over its database by applying `Replay.onBegin`,
`Replay.onComplete` and `Replay.onAbandon` inside a transaction. `ReplayMemory` is one for tests and for a single
process.

**A process can stop after the effect and before the reply is kept.** Nothing can then say what happened, and
`WhenOverdue` is the application's choice of what to risk: the effect twice, or a call that stays unanswered.

## What is proved

In a valid table at most one row matches a request, and any order of the rows gives the same answers. The overlap check
finds every pair of rows that can match one request, and refuses no other pair. These are theorems about a model in
F\*, and the library is compared with code extracted from that model.

Of the decision it is proved that a request is served only where every stage that was due let it through; that no
stage widens the scope another narrowed; that a refusal by the first step asks no stage anything; and that every
request gets an answer. What the application's own functions answer is assumed to be right.

Of serving it is proved that the reader of a body hands on no more than the limit, and refuses exactly the bodies that
are longer. That a handler runs only on a verdict to serve, and that each request has one answer, is tested.

That the adapter hands over what the server received is tested over real sockets, with the corpus. Some hostile requests are
refused by the server before the library sees them, and the tests name each. The loopback is held to the serve function and,
with the corpus, to Kestrel. It exercises no parser of a web server.

That a session is read, and its streams are closed, as said above is tested over real sockets, with the identity library and a
store in memory. What that library decides of a session is assumed.

Of the replay record it is proved that, between two runs of one key, the first attempt abandoned or what it left has
ended; that another call under the key is refused; that an attempt that was overtaken changes nothing; and that a
reply given again is the one its run completed with. That a store's begin is atomic is assumed.

[`proofs.json`](proofs.json) says what is proved, what is tested and what is assumed.

## This version

Which row answers a request, whether it may be served, the serving of it on Kestrel to callers with a session, and whether a
call sent again runs.
There is no replay store that outlives a process here yet. On another server an application builds the `ServerRequest`
itself, gives the target as it was received, and writes the `Response`: `Response.isServersOwn`, `Response.hasBody` and
`Response.contentLength` say which lines it drops, whether there is a body, and which length it says.

- [`spec/SPECIFICATION.md`](spec/SPECIFICATION.md): the rules, for a host in any language; `corpus/` holds its vectors.
- [`DECISIONS.md`](DECISIONS.md): why the rules are these.
- [`STABILITY.md`](STABILITY.md): the version, and what moves it.

`pwsh ./run.ps1` checks everything. It needs the .NET SDK `global.json` names, and downloads the pinned prover once.

Apache-2.0. See `LICENSE` and `NOTICE`.
