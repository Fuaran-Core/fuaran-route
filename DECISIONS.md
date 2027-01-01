# Decisions

The design decisions of `Fuaran.Route`, in the order they were made. A later entry that changes an earlier one says
so.

## D1: A route and its requirement are one row

A route stated in one place and its access rule in another can disagree, and the disagreement is a hole. Here they are
fields of one row. The requirement has no default: the row is a record, so it cannot be built without one, and a route
anyone may call says `Public` and why. A blank reason is refused, because it is not a reason.

The library is generic in the requirement. It names no principal: nothing here reads one, and what an application's
requirement says of a caller is the application's.

## D2: Overlap is refused, and row order means nothing

Most routers settle two routes that match one request by order or by a rule of precedence. Either makes the answer
depend on something a reader of one route cannot see. Here such a table is refused before anything is served, with both
rows and a request that both match. The property is proved (`route-one-row-or-none`).

## D3: The check is exact

The check could have refused every pair it was unsure of. It does not need to: over this pattern language the question
has an answer for every pair, and the check finds it, by building the one text of each length worth trying and testing
it with the matcher itself. Both directions are proved (`route-overlap-exact`), so the specification has no list of
pairs refused in error.

## D4: The pattern language is closed

Literal text, three capture types, literal text around one capture in a segment, and one trailing capture. There is no
regular expression, no optional segment and no alternation, because each would cost D3. Two routes that would have
needed one are two rows.

- An integer is ASCII digits. A sign, if a path has one, is literal text.
- An identifier has no `.`, so `/{name:identifier}` and `/robots.txt` stand side by side.
- A capture reads one character or more, so `{x:text}` never stands for nothing, and `ab{x:text}ba` does not match
  `aba`.

## D5: A trailing capture takes something

It takes one segment or more, and not one empty segment alone. That is the rule of D4, that a capture never reads
nothing, applied to the rest of a path. So `/files`, `/files/` and `/files/{*rest}` are three rows that do not overlap,
and a page at `/` stands beside a trailing capture at the root.

## D6: What a path is

It begins with `/` and is divided at every later `/`. An empty segment is a segment: `/a` and `/a/` differ, and a row
that answers both does not exist. Nothing is decoded or normalised, because a library that repairs a path matches a
different path from the one that is served. A text holding `?` or `#` is not a path and is answered by no row, so a
caller who passes a query by mistake is refused rather than matched on it.

## D7: Two case rules, stated by kind

Contracts, sessions, inbound calls and raw rows compare exactly: they are called by programs, and a narrower match is
the safer one. Pages and assets ignore ASCII case. People type page addresses, and an asset may lie on a file system
that ignores case, where two rows differing in case alone would be one file; the check now refuses them.

Folding is `A` to `Z` and nothing else. Full Unicode folding depends on a version of a table and on a culture, and two
hosts that disagree about it disagree about which row answers.

Reserved prefixes ignore ASCII case, whatever lies under them. A prefix only takes answers away from the fallback, so
the wider comparison is the safer one: `/API/x` is not answered with a document because `/api` was spelt in lower case.
For the same reason `/api` and `/API` are one prefix declared twice.

## D8: The kind carries the match

A row's kind is a closed union, and every case but the fallback carries the methods and the pattern. So a fallback with
a pattern, or a page with none, cannot be written, and validation has no refusal for either.

Class is a function of kind. A raw row has the class of an API: nothing is known of what its handler answers, and that
is the class that assumes least.

## D9: The fallback is not a pattern

It is defined as the answer when no other row matched, for a GET outside the reserved prefixes. A pattern that matched
everything would overlap everything, and an exception for it would bring order back. There is at most one.

Rows may sit under a reserved prefix, and usually do: the prefix keeps the fallback from answering for a route that is
missing there. A prefix is refused only when it is not one or is declared twice. `/` and `/api/` are not prefixes:
their empty segment would keep the fallback from `//x` or from `/api/` alone, which is not what either looks like.

## D10: Every refusal, with no early exit

A table that fails at start is fixed in one pass only if everything wrong with it is said at once. The list and its
order are part of the specification, so two hosts give the same list.

A refusal names rows by position. A row has no name of its own to give, and its pattern is in the surface the caller
holds.

## D11: Methods are a closed set, and GET is not HEAD

A row lists every method it answers, HEAD among them, because a method a row answers without saying so is a route
nobody wrote. `CONNECT` and `TRACE` are not in the set: neither is a route of an application.

## D12: A brace is doubled, and the type is written

`{{` and `}}` are the literal braces. `{name}` alone is refused: a default type would give a pattern two spellings,
and the type decides what overlaps. One spelling lets the reader and the writer be proved inverse
(`route-pattern-text-form`).

## D13: A validated surface is a type of its own

`Surface.find` takes a `ValidatedSurface`, and only `Surface.validate` makes one. A table nobody validated cannot
answer a request.

## D14: The model computes everything

Text is a list of UTF-16 code units, and the capture types, the case rule and the methods are functions in the model.
No theorem takes a parameter that says what matching means. The definitions are in `proofs/RouteModel.fst`, which is
extracted, and the theorems in `proofs/RouteTheorems.fst`, which is not.

## D15: The decision is two steps, and the host cannot order it

`Decision.head` reads a request and answers a matched request or a refusal. `Decision.admit` takes a matched request
and asks the host's functions. Two steps, because the first costs no lookup and needs no answer from a store: a
hostile request is refused before anything is asked about it, which is proved (`route-decision-total`).
`Decision.decide` is the two together. The order of the second step is one pure function, `Order.ofStages`, and is not
a parameter.

**Refused, never repaired.** A path that was decoded or shortened before it is matched is not the path that a handler,
a proxy or a file system then reads, and access checks have been passed by that difference many times. So each form
that two readers can take for two paths is refused, by name.

- *An encoded slash, a dot segment, a backslash and a broken `%` are looked for in the path only.* They matter where
  they change how a path divides or what a captured value is. A query may well hold `%2F`, and refusing it would
  refuse ordinary links.
- *A NUL and an overlong form are looked for in the query too.* Neither has an honest use in either place.
- *A `%` that begins nothing is refused.* Two decoders disagree about it. Refusing it means every `%` in a captured
  value begins an encoding, so a caller's decoder has nothing to guess.
- *A repeated slash is not refused.* An empty segment is a segment here (D6), so `/a//b` is a path of its own that a
  row must match, and a trailing capture says in its value that there were two.
- *Text encoded twice is not refused.* `%252F` is the honest encoding of the text `%2F`. It is a danger only to a
  caller that decodes twice, and the specification says once.

**The query is not matched, so there is no rule about it.** A repeated query key is not refused. The target is cut at
its first `?` and a match reads the path alone, so a repeated key cannot change the row or a captured value, and a
test holds that. A rule about repeated keys belongs to the change that first lets a row declare a parameter read from
the query.

**A reserved prefix in another spelling.** `/%61pi/x` is `/api/x` to a server that decodes and is not to a match that
does not. No row under `/api` can be reached by it, which is safe. The fallback would have answered it with a
document, which is not what reserving `/api` means, so the head step compares once more with ASCII encodings written
plainly, and the fallback then does not answer. It only takes an answer away. `Surface.find` is unchanged: it is given
a path, and answers for that path.

**The host fails closed.** An empty list of hosts means none, not any. The whole of the header is compared, port
included, because dropping the port would be a repair.

**Which rows call for the cross-site check is the library's table**, `RouteClass.checksCrossSite`. A browser sends a
person's cookies with a call another site makes, so an API row is checked whatever the method: a read can have an
effect, and a raw row's class is an API because nothing is known of it (D8). A page or an asset is opened from other
sites by design, so there only the methods that change something are checked. An inbound row's caller is not a
browser. `OPTIONS` is how a browser asks first, and is never checked.

**Where each stage stands.** Identify is first: every later stage is about somebody. The cross-site check is next: it
is cheap, and a request that fails it should not cause a lookup of grants. Narrow comes before admit, so that
admission is decided with the scope that will be used. The flood limit is last, so that a caller nobody admits cannot
use up the limit of one who is; and it is asked before an approval is put up, so that approvals cannot be asked for
without limit.

- *An anonymous caller on a row that is not public is refused by the library.* No host has to remember to.
- *A bad credential on a public row is served as an anonymous caller, and refused on any other row.* Refusing it on a
  public row would protect nothing, because a caller can leave the credential out. It would only harm a visitor whose
  browser still sends a session that has ended: the front page would refuse them, and so would the sign-in page, which
  is where `signIn` sends them. Nothing is hidden for long, since the first request to a row that needs somebody still
  tells the caller that the credential is not good. Changed on 2026-12-30, before any release: until then every row
  refused it. A handler on a public row therefore cannot tell a bad credential from none, and a host that wants to act
  on one there notes it in its own identify stage.
- *Narrow cannot refuse.* A principal with nothing on a row has an empty scope, and admit refuses it.

**Reason and told are two values.** The reason is for a log and is exact. What is told is a function of the reason and
the row's exposure and is small, so that what a client learns is decided in one place. Neither holds text of the
request.

- *A row of a development build is left out before matching in any other build*, so a hidden row and a missing row
  give the same reason as well as the same answer. In a development build its refusals tell that nothing is there, and
  the reason stays exact for the person developing it.
- *A path that answers another method says which.* That a path exists is not a secret for a row that every build has:
  a row that must not be known of is a row of a development build.
- *What is told names no status number.* The response that says it does (D17).

**The admission is a class with no public constructor**, and every handler type takes one: `RouteHandler`, for a caller
of `Decision` that has an answer of its own, and `RowHandler`, which serving runs (D17). A
record would have been simpler and could be written by anyone, or copied with another row in it. An admission can be
kept and used twice; nothing here says otherwise. `Unchecked.defaultof` and reflection are outside the claim, and
`proofs.json` says so.

**Repeated headers are given as they came.** `RequestHead` has a list of lines and no separate field for the host or
the body's length, so there is one source for each and a second `Host` line cannot be lost on the way in.

## D16: A replay record is changed by pure functions, and a store applies them

A client that lost a reply calls again. The record of the first attempt has three states, absent, in flight and
stored, and the change each act makes to it is a pure function of the record found: `Replay.onBegin`,
`Replay.onComplete` and `Replay.onAbandon`. They are the one statement of the rules. A store applies one inside its own
transaction, or under a lock, and decides nothing. There are three functions and not one over a union of acts, because
a begin and a complete have different answers, and one type for both would make every caller match answers it cannot
get.

**The port requires that begin is atomic, and cannot check it.** A store that reads and then writes runs a call twice
when two attempts come together. A test shows such a store doing it.

**An attempt has an identity, and an act by one that does not hold the record changes nothing.** Without it, an attempt
that was slow would store its reply over the record of the attempt that replaced it, or clear it. A store makes the
identity, at random, because a count kept in the record starts again when the record goes.

**A record that has ended is as none, in every rule.** So a store may remove it at any time and no answer tells whether
it has. The price is that a complete after the end is not held, even where no other attempt has begun: its reply is lost
to later attempts. The other choice would have made the answer depend on when a store last cleared up. The boundary
instant belongs to the end, for a deadline too.

**What follows when an attempt is overdue is the caller's choice, and has no default.** The process may have stopped
after the effect, and nothing in the record says so.

- *Run again*: the record ends at the deadline.
- *Outcome unknown*, for a time: nobody runs until that time has passed too, and each attempt is told that the outcome
  is unknown. The first attempt can still settle it.
- *An unknown outcome ends.* A record that never ended would stay for ever, and a client chooses its keys. The caller
  sets the time, as it sets the time a reply is kept, and a key protects nothing past either.
- *The choice is written in the record as the instant it ends*, beside the deadline, so two hosts that choose
  differently agree about one record. The choice of the attempt that ran is the one that counts.

**Another digest is refused before the state is read**, so another call under a key is never told to wait for the
first. Over a record that has ended there is no digest to differ from, under either choice.

**The digest covers what is called and the arguments.** A digest of the arguments alone would answer a key used again
for another method with the reply of the first. Each part has its length before it, so no two calls give the same
bytes, which is proved. What is called is written as UTF-16 code units, because that is what text is here: every text
has its bytes, and no two texts have the same. A digest is a type of its own, so arguments cannot be passed as one.

**A caller nobody identified has no scope, and its key is not kept.** Two such callers share no name, so a record under
a name made up for them could give one the reply of the other. The library makes a scope from a name that is not blank
and has no scope for anybody else. It cannot tell a name from a made-up one: that is the host's to keep. The cost is
that a public row does not run an anonymous call once. A host that can tell two such callers apart, by a session it
gave them, can name them by that.

**A reply is kept as it was given, a failure included.** Abandon is for a handler that had no effect and for nothing
else.

**Waiting is an answer.** The replay functions read no clock and start no timer; serving does (D17). There is no function here that runs a handler
between a begin and a complete: the specification gives the order of a host's acts in words.

**The store in memory has no limit on records that have not ended.** To drop one early would let a call run twice, and
to refuse a new one is a limit on callers, which a host has other means for.

## D17: Serving is a function from a request to a response, and a server is an adapter to it

The library had a decision and left running the handler to each host. Then every host writes the same things again, the
count of the body and the time limit among them, and a mistake in one is a request served that was not admitted. One
function now takes a request and answers a response. A server hands it a head and a function that reads the next piece,
and writes what it is answered. The library still depends on `FSharp.Core` alone and knows no server.

**A handler is bound to a row by the row's kind.** The kind holds the methods and the pattern, two rows of a valid surface
never have equal kinds, and a reader sees the route beside its handler. A position would change when a row is added.

- *Every fault is told, and none is left for a request to find.* A surface with a row that has no handler cannot be
  served, by its type.
- *A verifier is part of the binding of an inbound row.* An inbound row is identified by what it presents, and the usual
  proof is a signature over the exact bytes of the body, which no stage has seen. Were it the handler's to check, a
  handler that forgets would compile. A verifier on another row is a fault, because somebody expected it to run where
  the table says nothing is presented.
- *The handler then reads the bytes that were verified*, and not the server's again, so what is acted on is what was
  verified.

**`RowHandler` is a function, and `RouteHandler` stays as it is.** `RouteHandler` answers a type of the caller's, and has no
body to read. A host that serves in its own way still needs it.

**The library counts the body, and the handler cannot answer past the limit.** The refusal is made where the count is, not
where the handler looks at what its read answered. A handler that ignores it and answers 200 has answered nothing. The
piece that goes past the limit is dropped whole: a part of it would look like a body that ended.

**A time limit is a refusal at an instant, and not a request to a handler.** Code that does not look at its cancellation
would otherwise hold a request for ever. The price is that such code runs on after its caller was refused. Nothing in
.NET can stop it, and the alternative, waiting for it, protects nobody.

- *It covers everything from the match to the answer, the stages included.* A slow lookup holds a request as a slow
  handler does. The row says one number, and it is the time a caller waits for the response to begin.
- *It does not cover a body that is pushed.* Such a body may be open for hours by design. The server knows whether the
  client reads.
- *It is told as 503.* 504 would say that this server waited for another one. 408 would say that the client was slow.

**Four reasons and two things told are added**, and a decision answers none of them.

- `BodyPastLimit` is told as a body too large, as `BodyNotTaken` is. They are two reasons because one is known from the
  headers, before any stage is asked, and the other only when the bytes have come.
- `NotVerified` is told as forbidden. It is not told as a need to sign in: the caller is another system, whose key or
  bytes are wrong, and there is no page to send it to.
- `TimeLimitReached` and `ServingFailed` are told as `TimedOut` and `Failed`. None of the eight things told before says
  either.
- *A row of a development build tells that nothing is there for these too.*
- *A new member of a closed set breaks a complete match.* Nobody has been given 0.1.0, so nothing is broken by it here.
  After a release the same change moves the version.

**What raises is refused as a failure, and given to the application apart from the record.** An exception may hold any
text, and the record holds none of the request's. What is raised after the end is dropped: the request has been told of
once.

**The record is not waited for.** A log that is slow or has stopped then costs no request. The price is that a record can be
lost when a process stops, and that notes pile up where nothing takes them.

**An approval is answered by a function of the application.** The library cannot know whether to answer that somebody was
asked, or to wait. The function has the row's time, so one that waits for a person needs a row that allows it.

**A refusal has no body, and an application does not change it here.** What a client learns is decided in one place (D15).
An application that wants a page for a 404 puts it in what writes the response, where it sees the status.

**A response is checked before it is given to the server.** A line end in a header lets text from a request begin another
header or the body. Servers differ in whether they refuse one, so it is refused here. A status under 200 is not a
response that ends a request.

**The clock is given.** A `TimeProvider` has the time and the timers, so the tests move the time by hand. The replay
functions still read none (D16).

**The model covers the count and nothing else.** Whether the reader hands on more than the limit is arithmetic over any list
of pieces, so it is proved. The one end of a request is a race between threads. A model of that would be a model of .NET,
and it is tested.

## D18: The Kestrel adapter hands over what the server received, and decides nothing

Every host on ASP.NET Core would write the same code between Kestrel and `Serve.request`, and the first mistake in it is the
one the head step exists for: a target built from a path that was already decoded. It is a second package, so the library
still takes no server on. It has no rule of its own about access, a limit or a refusal.

**The raw target, and nothing else.** The framework offers a path, a path base and a query, each decoded or changed by what
stands in front. A target put together from them would match what was not sent.

**What the server refuses is named in the tests, and not claimed.** Kestrel answers some hostile requests before any code of
ours runs. The tests list them, and fail in both directions: a new version of the server that lets one through, or stops
one more, is seen. The library's own refusals are told and noted; these are not.

**The server's limit on a body is turned off for each request.** It would refuse a body that a row allows, with a failure in
the middle of a read. Raising it to the largest row's would need the adapter to read the rows, and would still be a second count of
the same bytes. The library's count is the limit. A body that nobody reads is bounded by the server, which drops it for a
few seconds and then ends the connection.

**The mount is the end of the pipeline.** Were it to pass on what no row answers, a route added after it would be served with
no row, and the table would not be the whole of what is served. What stands in front can still answer without the table. That
is in view where the application is composed, and cannot be prevented here.

**A client that has gone is a cancellation and not a failure**, in a read too, where the server tells it by raising. Else every
closed browser would be an error in the log. A body that is broken or too slow is a failure, as the server tells it. The
library has no refusal for it, and one made here would be a decision.

**A pushed response is registered before its first byte, with a register that knows what closes it.**

- *The register and the key are one value.* Changed on 2027-01-01, before any release: until then the options had a field for
  each. A host that gave the register and left the key at none, or at another register's, had streams that outlived their
  session, and nothing said so. Two fields of one record would be no better, since a copy can change one of them. So the
  adapter hands over what it knows, the head, the principal and how the stream is ended, and the register alone makes a key of
  it, if it has keys. An application that wants nothing to close its streams writes that.
- *A response does not say whose it is.* The adapter notes what identify answered, so the caller is not looked up again.
- *A register begins a request, and can refuse its stream.* A session can end between identify and the registration, and a stream
  opened then would outlive it. Changed with the above: the adapter handed over a count of closes, which only the register in
  memory read. Every other register had to answer a number that meant nothing. Now a register is told that a request begins,
  and keeps to itself what it notes then: memory its count, one over a shared store perhaps a mark of that store, which is why
  the step may wait. One that looks the session up notes nothing. Closing a key was in the port too, and the adapter never
  asked for it. It is now the memory's own.
- *The register in memory refuses where it no longer knows.* It keeps a stated number of closed keys, so its size is bounded. A
  refused stream is opened again by its client. One that outlives its session is not noticed.
- *A closed stream is cut off, not ended.* A proper end would tell the client that it has the whole body. It is also the only
  way to end a flush that waits for a client that does not read.
- *The function that pushes is run only once its response has been begun.* Changed on 2026-12-31, before any release: until
  then the function of a refused stream was run, so that it could release what its handler had opened. It could not be relied
  on for that, since it was not run for `HEAD`, for a status with no body, or for a client that had already gone. There is
  now one rule for every case, and what the function needs, it opens and releases itself.
- *A push says what the server has said.* Kestrel lets go of a flush that waits before it says that the client has gone, and
  what it answers to the flush is the same as where the client took the piece. What else it can be asked was looked at: the
  end of the connection comes as late, and a second flush tells at once over HTTP/1.1 but not always over HTTP/2. To wait
  after each push would be to guess how long, and would slow every one. So true promises little, and false is final.
- *The function that pushes learns of it at its next push.* The library gives it no other sign, and a function that pushes
  nothing for an hour holds its response open for that hour.

**What a handler says of the framing is dropped**, and not refused. A length that is wrong would cut the body or leave the
client waiting; the server knows the right one. A handler carried over from another framework often has the line.

**A header line the server refuses is answered as a failure.** The library checks the characters that could begin another
line. Kestrel refuses more, and only when the line is set. Nothing has been written then, so the client can still be
answered as the library answers a failure.

**The server's limits are set here, and have defaults.** They are the only limits on what comes before the decision. Kestrel's
own allow a header block of 32768 bytes and 100 lines, and the same is kept, stated. A limit under what the head rules allow
would refuse what the table takes, so it stops the start. The server counts bytes over all lines and the rules count
characters of one, so what can be held is that one line of the largest size fits.

**An application that must not run does not start, and every reason is told at once.**

- *The posture has no default.* A default of production stops every first try; a default of development goes unnoticed where
  it matters.
- *Production says whether a proxy is in front.* Changed on 2026-12-31, before any release: until then production always
  needed a trusted proxy, and an application with none had to name a range it does not use, or run as development. A check
  that is met by a made-up answer checks nothing. The two are opposite: behind a proxy, somebody must be named who may say
  who a request is from; with none, nobody may say it. So the second does not start where the framework is told to read
  any forwarded header, whomever it trusts, since the framework's own switch for them trusts every peer.
- *The trusted proxies are read where the framework's middleware reads them.* A second setting could say one thing while the
  middleware did another. The framework's own entries for the local machine do not count, since nobody chose them; and two
  empty lists trust every peer. Options handed straight to the middleware are not in the services, and are not seen.
- *The warning of the development posture says what was not checked, and not what is trusted.* Whom the framework trusts
  depends on what else is set, and in most applications it is not every peer.
- *The floor is 10.0.16*, for the runtime and for the framework apart, since they can be installed apart. Published security
  advisories of the platform name releases of .NET 10 before it.
- *Another server is refused*, a test server among them. The raw target is a promise of Kestrel's, and one that hands over a
  decoded path would undo the head step without a sign.
- *It raises.* A result can be ignored, and then the application would serve with nothing mounted or with what was refused.

## D19: A client is tested against the table in process, through a transport that decides nothing

What spans a client library and the table is tested and not proved: that a call reaches one run of a handler, or a refusal.
Such a test otherwise starts a server on a port, or gives the client a stub and tests nothing of the table. The loopback is
an `IHttpTransport` of `Fuaran.Transport` that calls `Serve.request`. It is a package of its own, so neither the library nor
the adapter depends on a client's seam, and it is for tests alone.

**The address is cut as text.** The `Uri` of the base library removes dot segments and decodes, so a hostile target would be
repaired on the way and every test of it would pass. An address with no path gets `/`, since HTTP cannot say an empty
target and every client writes that.

**A fragment is dropped, and the spaces and tabs at the ends of a request's contents are taken off.** The loopback
sends what a client sends, and asks the table only what a server would hand it. HTTP has no place for a fragment, and Kestrel
takes those spaces off before the table sees a line. Kept, either would be refused here and served outside: a link with a
fragment, or a credential read from a file with a space at its end. Both are cut before the test's own change to the request,
so a test can still send either.

- *The cut is at the first `#` of any address*, also of one that is neither absolute nor a path. A client that sends such an
  address at all sends no fragment with it.

**The host is the request's own, then the address's, then the test's.** A client that is set up for another host then fails
here as it would outside. The host the test names stands for the base address of a client that calls by path. The user and
the usual port are left out, since no client sends them in that line.

**A body is announced here, as every client announces one.** A row that takes no body refuses it by that line, so a client
that sends one to the wrong row finds out.

- *A length that is not the body's raises.* Over a socket the body would be cut, or waited for, and the base library's client
  raises too. Passing it on would make a test pass that fails outside.
- *What a client cannot say is one function over the request.* An option for each such thing would be a list that is never
  complete. The function is the last to touch the request, so what the table is given is in the test's hands.

**A body's pieces share their bytes.** A server reads into the same bytes again. A handler that keeps a piece without copying
it, or takes the first piece for the whole, would pass here and fail outside if every body came as one array.

**What a server does to a response is done here where a client can tell**: the lines it drops, the length it says and the
responses with no body, by the library's own rules (D20), and a header line it does not write. That last one is a rule of
Kestrel's, and without it a name with an accent in a header passes every test and is a 500 in production. The tests hold each to
Kestrel over a socket, in both directions, so a new version that differs is seen.

**One piece waits for the reader.** A push to a socket answers before the client has read it, so none waiting would be
stricter than any server. A larger number would let a handler that ignores its client run on in a test. The bound is on
pieces and not on bytes, because a piece is as large as the handler made it.

**A body that breaks off raises in the client, with nothing of why.** An early end would be taken for the whole. What was
raised is handed to `Failed` alone, as over the adapter, because a client outside never learns it.

**A call whose client cancels is one whose client left**, and nothing else is made of it. A stream that has been answered is no
longer the call's: it is left by abandoning it or by cancelling a read.

**The helpers are few.** Stages from a table of callers, a host around them, and a clock.

- *The stages never say that a request is cross-site or past its limit.* A count of a window is what an application writes, and
  a test about it needs the application's.
- *The host writes what a handler raised to the standard error.* The client is told only that the request failed, and a test
  that sees a 500 has nowhere else to look.
- *The clock refuses a timer that repeats*, where running it once would be wrong and silent. The other tests here use the same
  clock, which was theirs.
- *A timer runs only while the test moves the clock*, one with a wait of zero too. Running that one at once would be inside
  the call that sets it, or on a thread the test does not wait for, and the system's clock does the first to nobody.

**What a client of HTTP/1.1 reads is what is given**, so the spaces at the ends of a content are taken off. Over HTTP/2 the base
library's client keeps them, and the specification of HTTP/2 allows no such content, so a handler has no use for them.

## D20: What every server makes of a response is said once, in the library

Which header lines are the server's, whether there is a body, and which length is said stood in the adapter and again in the
loopback. The two differed: to a `HEAD` answered with 204 or 205 and bytes, the adapter said the length of the bytes, which
Kestrel lets no such response have, and the client got no response. Each rule is now one function beside `Response`, which
both call: `isServersOwn`, `hasBody` and `contentLength`. They are public, since an application on another server needs
the same three and would write them a third time.

**They are HTTP's rules and no server's.** So they are in the library, which still knows no server. What Kestrel alone refuses,
a character outside ASCII in a header line, stays with the adapter, and with the loopback that imitates it.

**The length belongs with the other two.** It follows from the method, the status and the body, and the adapter and the
loopback need the same answer. Left out, it would be the one rule of the three that could still differ.

- *A 205 says zero, to `HEAD` too.* A 205 never has a body, and Kestrel says zero to a `GET` by itself. `HEAD` asks
  for what `GET` would have said, so there is one rule for every method.
- *A response to `HEAD` with no bytes says no length.* Its handler may have left the bytes out because it was asked with `HEAD`.
  Zero would then be wrong, and saying nothing is allowed.
- *A 304 says a length to `HEAD` alone.* It may say one to a `GET` too, but the length would be that of what was not sent, and
  a handler that answers 304 seldom has that.
- *The adapter sets it for every response, where it is none too.* What stands in front can have set a length, which is of
  another body. Kept, it cut a pushed body off and the client took the piece for the whole, and it made a 204 a failure.

**A line with an empty content is written.** HTTP allows one, and a handler that gives one means it. The framework's function
that adds a line leaves it out where it is the first of its name, so the adapter sets the lines itself.

## D21: Sessions are read in a package of their own, by one call that leaves nothing to forget

An application whose callers sign in with `Fuaran.Identity` had to write the identify stage, the clearing of a cookie, the
register of streams and the sweep itself. Each has a mistake that no type refuses and no first test shows. They are now
`Fuaran.Route.Identity`. Only an application that takes it takes the identity packages.

**It depends on both identity packages.** The sessions, their store and the decision are in `Fuaran.Identity`. The lock under
which a session is found, decided and kept, and the register that a sign-out closes, are in `Fuaran.Identity.AspNetCore`. In
this process a second lock beside the first would let a request bring back a session that was being signed out. Between
processes nothing stops that, as section 16.7 of the specification says.

**One function registers the identity library, and answers the two things the table needs.** The choice was between that and
functions that read what an application had registered by itself. The library does not let its options be read back, so the
clock, the cookie's name and the store would have been said twice, and could differ. Said once, they cannot. What clears the
cookie and what sweeps are added by the same call, in front of the pipeline and beside it, so that an application has no order
to get right. What is left to get wrong is refused at the start: the sessions registered twice, options the identity library
refuses, no store. An application can still give another register beside this identify stage, and a sign-out would then leave
the streams of its session open. Neither value can be seen from the other at the start, so the stage refuses to answer, and no
request is served. The register without the stage is not refused: a caller that is not a session's has no session to end.

**Identify is never given the request.** The identity library keeps its answer in the context it is asked with, and Kestrel
gives the context of a request that is over to the next one on the connection. A store that answers late would then have written
one caller's session into another's request. Each question has a context of its own, made of the `Cookie` lines. What was found
goes to the register and to the response by a value that the request's own flow of execution carries, one for each request and held
by nothing else.

**The principal is made from the subject alone.** With the identifier of the session beside it, a handler could revoke that
session, or list an account's others. It is also the session's credential, and would then be in every principal, which is what
applications log and compare. A handler that signs out needs neither.

**What a request presents.**

- *A visitor's session is anonymous, and not a principal.* Nobody signed in to it. Its cookie stays.
- *An `Authorization` line with no session is anonymous.* It may be a proxy's, or that of a scheme the application reads
  itself. Refusing it would close every row that is not public to an application behind a password at its proxy.
- *Where two cookies have the session's name, the last counts.* The identity library reads it so, and a sign-out ends the
  session it reads. A rule here that refused two would part the two. A page on a sibling domain can set such a second cookie,
  and that is for the cookie's name to prevent: the browser takes one that begins with `__Host-` from that host alone.
- *A store that raises is a failure.* The session may be good, so nothing is cleared.

**The cookie is cleared as the response starts**, so that a refusal and a failure clear it as a page does. A response to which
a handler gave a line for that cookie is left alone. A response
that clears it may not be cached: a public page with a clearing in it, given to others by a cache, would sign them out. That
replaces what the handler said in `Cache-Control`, and a refusal to keep one page costs less.

**A clearing can take a newer cookie with it.** A sign-in ends the session it replaces, a visitor's too, so a request that
another tab sent just before, with a cookie that was good, is refused if it is read just after. Its answer clears the new
cookie. A browser has no clearing that depends on the content. Not clearing at all would send a dead cookie with every request
for as long as the browser keeps it. The user signs in again, which is the smaller harm.

**A stream is registered first and looked up second.** A session that ends before the registration is then found ended, and one
that ends after it is closed by what ended it. The identity library's own look-up writes nothing.

**A visitor's stream is under no session.** Under the visitor's it would be closed when the visitor signs in. But it was opened
as nobody's, sends what anyone may see, and would have to be opened again at once. A page that shows more once somebody has
signed in opens its stream again itself.

**The package runs the sweep.** The identity library has one and nobody calls it, and without it a session that expires keeps
its streams. How long it waits is the host's to say, and it has no default: it is how late an expiry closes a stream.
A sweep that fails is told to a function of its own. The host's `Failed` is in the value that is mounted, which this call comes
before, and most give the same function to both.

**Signing in and out are two functions of `Sessions`, and not rows.** Which path signs in, what it asks for and where it goes
next are the application's. What is the same for each is the act on the session, which the identity library does on a context,
and a handler has none. An application that wrote that itself could forget the lines of the cookie, or take the request's own
context, which may be another request's by then.

- *They are given no session and no admission.* The session is that of the request that is being served, which the same value
  carries that the identify stage wrote to. A handler could hand over an admission it kept, or a session it read from a form.
  This way another session cannot be ended by mistake. The price is that a test of a handler alone must put the function in
  its place.
- *The cookie goes into the response by itself.* The functions could have answered its lines for the handler to add. Three
  mistakes would then be open. Where the handler leaves them out, the old session has ended and the browser has no other.
  Where it fails after the sign-in, the same. And where its reply is kept to be sent again, a session's credential is in the
  record. The lines are added at the place that clears a cookie, so there is one rule for what a response says of it. What a
  handler loses is the sight of them, and an application that wants a cookie of another make gives its own line, which stands.
- *A sign-in whose response can no longer say so is undone.* A row's time can be over while the store is asked. A good
  session that no browser has would stay until it expires. The act is not stopped half way, since the old session may have
  been removed by then.
- *Options that cannot sign in do not stop a start.* An application may only read sessions that another signs in to. The
  function raises at its first use, before anything ends.

**What this costs.** The principal's function takes one argument, and a second would break it. The package moves with every
breaking release of the two identity packages, and their options are in its surface.
