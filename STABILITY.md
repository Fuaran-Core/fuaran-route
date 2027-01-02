# Stability

The version record of `Fuaran.Route`, `Fuaran.Route.AspNetCore`, `Fuaran.Route.Identity` and `Fuaran.Route.Testing`, newest
first. All ship at the one `<Version>` in `Directory.Build.props`, so a change to one moves all.

## How a change moves the version

The public surface is every public type, field, case and function, and every rule of `spec/SPECIFICATION.md`: the
pattern language, which row answers, which surfaces are refused, how a request is decided and served, and what becomes
of a replay record.

- **A new case on a union, or a new field on a record, is breaking**: it breaks a match that was complete, or a
  construction. While the version is `0.x` a breaking change moves the minor version.
- **A change to which row answers a request, or to whether a surface is valid, is breaking**, whatever it does to the
  types.
- **A change to which requests are refused, to the order of the stages, or to what a refusal tells is breaking**, for
  the same reason.
- **A change to what the body limit or the time limit covers, to the response to a refusal, to what a server makes of a
  response, or to which bindings are at fault is breaking.**
- **A change to a digest, to when a replay record ends, or to what an act on one is answered is breaking.** A store
  holds records an earlier version made: under another form of digest, a retry of a call would be refused as another
  call.
- **A change to what the adapter hands over, to what stops an application from starting, to a default of a server limit, or to
  when a stream is closed or refused is breaking.** So is a higher floor for the runtime. What Kestrel refuses itself is
  Kestrel's, and can change with its version.
- **A change to which sessions are somebody's, nobody's or refused, to when a session's cookie is cleared, to what ends its
  streams, or to what stops an application with sessions from starting is breaking.**
- **A change to what the loopback sends of a request, to what a client of it is answered, to how many pieces wait for a
  reader, or to when `ManualTime` runs a timer is breaking**: a test that passed can then fail.
- **A new function or module** is additive.
- **A fix** that brings the code to what the specification already says moves the patch version.

A version that has not been tagged is a draft slot: additive work joins it without moving the number. Before the first
version was published there was no reader of any contract, so a breaking change joined that draft too: `Reason` and
`Told` gained members in this way. From `0.1.0` on there are readers, and a breaking change moves the minor version.

## 0.1.0

Released on 2027-01-01: tagged `v0.1.0` and published on nuget.org. The first version.

- The pattern language: `Capture`, `Segment`, `Pattern`, its text form (`Pattern.read`, `Pattern.write`) and its
  defects (`Pattern.defects`).
- The row: `Method`, `Match`, `Kind` with `Kind.classOf` and `Kind.caseRule`, `Requirement`, `Limits`, `Exposure`.
- The surface: `Surface.validate` to a `ValidatedSurface` or every `Refusal`; `Surface.find`; and `Surface.answer`,
  which answers an `Answer`, the row with what its captures read (`Captured`).
- The head step: `Decision.head`, over a `RequestHead` of `HeaderField`s and the `HeadRules`, with a `HeaderLimit` for
  each class in `HeaderLimits`. It answers a `MatchedRequest` or a `Refused`, which has a `Reason` and what is `Told`.
- The admission step: `Decision.admit` over the host's `Stages`, which answer an `Identity` and an `Admittance`. Its
  `Verdict` is an `Admission`, an `Approval` or a `Refused`; an admission names its `Caller`. `Decision.decide` is both
  steps. `RouteClass.checksCrossSite` is the table of the cross-site check.
- `RouteHandler`, for a caller of `Decision` that serves in its own way.
- The replay record. Its names are `ReplayKey`, `ReplayScope`, `ReplayId`, `ReplayDigest` and `ReplayAttempt`. A
  `ReplayRecord` is changed by `Replay.onBegin`, `Replay.onComplete` and `Replay.onAbandon`, which are pure, and
  `Replay.hasEnded` says when it is as none. A `ReplayCall` holds the two choices, `ReplayInFlight` and `ReplayOverdue`;
  a begin is answered a `ReplayOutcome`, and the others a `ReplayHold`.
- The port `ReplayStore`, and `ReplayMemory`, a store for one process.
- Serving: `Serve.request`, over a `ServeHost`, a `ServedSurface` and a `ServerRequest`, answers a `Response` with a
  `ResponseBody`. `Response.ofTold` is the response to a refusal. A `ServeRecord` has a `ServeVerdict` and a
  `ServeOutcome`.
- What a server makes of a `Response`: `Response.isServersOwn: HeaderField -> bool`, whether a header line is the server's to
  write; `Response.hasBody: method: string -> status: int -> bool`; and
  `Response.contentLength: method: string -> response: Response -> int option`, the length it says.
- The binding of handlers: `RowBinding.create` and `RowBinding.inbound` take a `HandlerForm`, a `RowHandler` and, for an
  inbound row, a `BodyVerifier`; `ServedSurface.bind` answers a `ServedSurface` or every `BindingFault`. A handler reads a
  `RequestBody`, each read a `BodyRead`.
- The reasons `BodyPastLimit`, `NotVerified`, `TimeLimitReached` and `ServingFailed`, and `TimedOut` and `Failed` of what is
  told. A decision answers none of them.
- The specification and the corpus.
- The model and its theorems, with `proofs.json` stating what is proved, tested and assumed.

`Fuaran.Route` depends on `FSharp.Core` alone.

`Fuaran.Route.AspNetCore`, which depends on `Fuaran.Route`, `FSharp.Core` and the ASP.NET Core shared framework:

- `Adapter.mount`, over `AdapterOptions`, a `ServeHost` and a `ServedSurface`.
- The start: `Posture`, whose production has a `Front`; `ServerLimits` with `ServerLimits.standard`, and `Start.faults` over the `Surroundings`, which
  `Surroundings.ofApplication` reads. It answers every `StartFault`, which `StartRefusedException` holds. `Start.floor` is the
  oldest release it runs on.
- The register of pushed responses: the port `StreamRegister`, which begins a request, is given an `OpeningStream` and answers a
  `StreamRegistration`. `StreamMemory` is one for a single process, by `StreamMemory.KeyedBy`, and its `Close` closes a key.
  `StreamRegister.closedByNothing` is for an application whose streams nothing closes.

`Fuaran.Route.Identity`, which depends on `Fuaran.Route`, `Fuaran.Route.AspNetCore`, `Fuaran.Identity`,
`Fuaran.Identity.AspNetCore`, `FSharp.Core` and the ASP.NET Core shared framework:

- `Sessions.add`, over `SessionSettings` and the application's services, answers a `Sessions`: what fills `Stages.Identify`
  and `AdapterOptions.Streams`, and `SignIn` and `SignOut`, which a handler calls.

`AdapterOptions`, `Subject`, `SessionMethod` and, in what it does, the whole of `Fuaran.Identity.AspNetCore` are in its surface.
A release of either identity package that breaks its contract breaks this one too. No other package here depends on them.

`Fuaran.Route.Testing`, which is for tests and depends on `Fuaran.Route`, `Fuaran.Transport` and `FSharp.Core`:

- `Loopback.transport`, over `LoopbackOptions`, a `ServeHost` and a `ServedSurface`, answers an `IHttpTransport`.
  `Loopback.toHost` makes the options, and `Loopback.unannounced` is for their `AsSent`.
- `TestStages.ofTable`, over `TestCaller`s, and `TestHost.create`.
- `ManualTime`, a clock that a test moves.

A release of `Fuaran.Transport` that breaks its contract breaks this package too, since `IHttpTransport` is in its surface.
