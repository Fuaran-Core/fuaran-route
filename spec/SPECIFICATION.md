# Fuaran.Route: specification

What a route table is, when it is valid, which row answers a request, and whether the request may be served, stated so
that a host in any language can implement it. `corpus/` holds the vectors an implementation is checked against.

Sections 1 to 7 are the table and its answer. Sections 8 to 10 are the **decision**: a request is served, waits for
approval, or is refused. Section 11 is the **replay record**, with which a call that is sent again runs once. Section 12
is **serving**: what a server hands over, and what it is answered. Section 16 is how callers are read from **sessions**.

## 1. Text

Text is a sequence of UTF-16 code units. A host whose strings are something else compares as if they were: the
ASCII characters this document names are single units in every encoding, and a comparison with no folding is
equality.

**ASCII folding** takes `A` to `Z` as `a` to `z` and leaves every other character as it is. No other folding is
used anywhere: `É` and `é` differ under both case rules, and so do `K` (U+212A, the kelvin sign) and `k`.

A row compares its literal text with a path under one of two **case rules**: *exact*, or *ignoring ASCII case*,
under which two characters are the same when their folded forms are equal. Section 5 says which rule each kind has.

## 2. Paths

A **path** is a text that begins with `/` and holds no `?` and no `#`. Its **segments** are what lies between one
`/` and the next, and after the last:

| Path | Segments |
|---|---|
| `/` | one empty segment |
| `/a` | `a` |
| `/a/` | `a`, and an empty segment |
| `/a//b` | `a`, an empty segment, `b` |

An empty segment is a segment. So `/a` and `/a/` are different paths, and neither is turned into the other. A text
that is not a path is answered by no row, the fallback included.

The path is taken as given. Percent-encoding is not decoded, and dot segments, backslashes and repeated slashes are
not removed; `%2F` is three characters of a segment. A match never reads a query: a caller passes the path without
it. The head step (section 8) refuses the paths that a server and a handler can read in two ways, before it matches.

## 3. Patterns

A **pattern** is a sequence of one or more segments, each of which is one of:

- **literal** text, which may be empty;
- a **capture**, with a name and a type, and with literal text before it, after it, both or neither;
- a **trailing capture**, with a name, which is the last segment and has no text around it.

There is no regular expression, no optional segment and no alternation.

### 3.1 Capture types

| Type | Reads |
|---|---|
| `text` | one or more characters, of any kind |
| `integer` | one or more of `0` to `9`. A sign is not part of it, and leading zeros are read |
| `identifier` | one or more of `A` to `Z`, `a` to `z`, `0` to `9`, `-` and `_` |

Every integer is an identifier, and every identifier is text. A capture never reads nothing.

### 3.2 Matching

A pattern matches a path when they have the same number of segments and each segment of the pattern matches the
segment in its place:

- Literal text matches a segment equal to it under the case rule.
- A capture matches a segment that begins with the text before, ends with the text after, is **longer than the two
  together**, and has between them only characters the capture's type reads. The text before and after compare under
  the case rule. `ab{x:text}ba` matches `ab-ba` and not `aba` or `abba`.

A pattern that ends in a trailing capture matches when the segments before the trailing capture match the path's
first segments and the rest of the path is **one segment or more, and not one empty segment alone**:

| Path | `/files` | `/files/` | `/files/{*rest}` |
|---|---|---|---|
| `/files` | matches | | |
| `/files/` | | matches | |
| `/files/a`, `/files/a/b`, `/files/a/`, `/files//` | | | matches |

### 3.3 Text form

    pattern    = 1*( "/" segment )
    segment    = literal / literal capture literal / trailing
    literal    = *( character / "{{" / "}}" )
    capture    = "{" name ":" type "}"
    type       = "text" / "integer" / "identifier"
    trailing   = "{*" name "}"
    name       = ( letter / "_" ) *( letter / digit / "_" )
    letter     = "A" to "Z" / "a" to "z"
    digit      = "0" to "9"
    character  = any character but "/" "?" "#" "{" "}"

A brace in literal text is written twice. Braces are read from the left, so `{{{x:text}}}` is the text `{`, a
capture, and the text `}`. The type is always written. Names are compared exactly, and no two captures of a pattern
have the same name.

A reader accepts this form and nothing else, so a pattern has one spelling, and what is written for a pattern is
read back as that pattern. Any other text has one reason. A text that does not begin with `/` is `notRooted`. Otherwise
the text is divided at every `/` after the first, and the segments are taken in order. Within a segment:

1. Literal text runs to the first `{` that is not doubled, which opens a capture. A `}` that is not doubled, met before
   it, is `unmatchedBrace`. With no such `{`, the segment is literal text.
2. The capture runs to the next `}`. If there is none, the segment is `unmatchedBrace`.
3. Literal text runs on from there. A `}` that is not doubled is `unmatchedBrace`; a `{` that is not doubled is
   `secondCapture`, whatever follows it.
4. If what stands between the braces begins with `*`, the capture is a trailing one, and literal text on either side is
   `textAroundTrailing`. If not, the name is what comes before the first `:`, and what comes after it must be exactly a
   type: otherwise, or with no `:`, the segment is `notACapture`.

When every segment has been read, the reason is the first defect of the pattern, if it has one (section 3.4). A name
that is not a name is found there.

### 3.4 Defects

A pattern can also be built as a value. These are its defects, each at a segment's position from 0; the first four
rows are listed before the last two, and each group in the order of the segments.

| Defect | When |
|---|---|
| `noSegment` | the pattern has no segment |
| `notPathText` | the segment's literal text holds `/`, `?` or `#` |
| `afterTrailing` | the segment follows a trailing capture |
| `badName` | the capture's name is not a name |
| `repeatedName` | an earlier capture, well named, has the same name |

A pattern with one of the first three matches no path.

### 3.5 Captured values

Each capture of a pattern that matches a path has a **value**, and the values are answered in the pattern's order, each
with its capture's name. A capture's value is what lies between the text before it and the text after it. A trailing
capture's is the rest of the path, with its `/`s and without the one before it: `/files/{*rest}` reads `a//b/` of
`/files/a//b/`.

**A value is the path's own text. It is not decoded**, so the value of a text or a trailing capture may hold
percent-encoding. `integer` and `identifier` values never do: `%` is neither. A caller that decodes a value:

- decodes it once, after the match, and does not match or compare a path again with the result;
- takes the decoded text as input from the client. Over a request the head step has passed, it cannot hold a `/` that
  was encoded once, a backslash, a NUL or an overlong form, and every `%` in it begins an encoding. It may still hold
  any other character, bytes that are not UTF-8, and text encoded twice.

## 4. Requests

A request, as far as a match reads it, is a method and a path. A row may list `GET`, `HEAD`, `POST`, `PUT`, `PATCH`,
`DELETE` and `OPTIONS`. Methods compare exactly, and a request with any other method is answered by no row. `GET`
does not stand for `HEAD`: a row that answers both lists both.

## 5. Rows

A **row** holds:

- a **kind**, from the closed set below, and, for every kind but the fallback, a **match**: a set of methods and a
  pattern;
- a **requirement**: public, with a written reason, or the application's own. It has no default. A form of the
  table in which a requirement may be left out does not implement this specification;
- **limits**: the largest body in bytes; a flood limit, which is a number of requests in a number of seconds, or a
  written "none"; and a time limit in milliseconds;
- **exposure**: the schema versions the row serves, and whether it exists in a development build only.

A row's **class** and **case rule** follow from its kind and are never stated:

| Kind | What serves it | Class | Case rule |
|---|---|---|---|
| `contract` | a service contract mounted at a path | API | exact |
| `session` | a session held by the server | API | exact |
| `page` | a document | page | ignoring ASCII case |
| `asset` | read-only content | asset | ignoring ASCII case |
| `fallback` | the document of section 7 | page | ignoring ASCII case, for reserved prefixes |
| `inbound` | a call from another system | inbound | exact |
| `raw` | a handler written by hand | API | exact |

Limits and exposure do not change which row matches, or whether two rows overlap: a row of a development build
overlaps as any other does. The decision reads three of them: whether the body limit is zero, the flood limit, and
whether the row exists in a development build only. Serving reads the body limit and the time limit. The schema
versions are carried for what serves the row.

A row **matches** a request when its methods hold the request's method and its pattern matches the request's path
under the kind's case rule. A fallback matches nothing.

## 6. Surfaces and validation

A **surface** is a list of rows and a list of **reserved prefixes**. The order of the rows means nothing.

Validation answers that a surface is valid, or **every** refusal it earns. It has no early exit. Rows and prefixes
are named by position from 0. Raw rows are counted, and a surface may be validated on the condition that it has none.

| Refusal | Names | When |
|---|---|---|
| `pattern` | a row, a defect | the row's pattern has the defect |
| `noMethod` | a row | the row lists no method |
| `noReason` | a row | the row is public and its reason holds no character above U+0020 |
| `rawRow` | a row | the row is raw and the condition is that there is none |
| `overlap` | two rows, a request | the request is one both rows match |
| `secondFallback` | the first fallback, and a later one | the surface has a fallback already |
| `prefix` | a prefix, a defect | the reserved prefix is not one (section 6.2) |
| `repeatedPrefix` | two prefixes | they are the same under ASCII folding |

They are listed in this order: the refusals of each row, in the order of the first four lines above, row by row; the
overlaps, by the first row and then the second; the second fallbacks; the prefixes' defects; the repeated prefixes.

### 6.1 Overlap

Two rows **overlap** when some request matches both. Validation refuses exactly the pairs that overlap: every pair
that can match one request is refused, and **no pair is refused that cannot**. There is no case in which the check
cannot tell.

What an implementation needs to get right:

- Captures of different types overlap, because `7` is an integer, an identifier and text.
- Text around a capture meets literal text, and other text around another capture, inside one segment.
  `/a{x:text}` and `/{y:text}b` overlap at `/a0b`. `/ab{x:integer}` and `/{y:text}b1` overlap at `/ab1`, where the two
  texts share a character. `/ab{x:text}ba` and `/aba` do not overlap.
- A row that ignores case and a row that does not overlap where one request satisfies both: a page at `/About` and a
  raw row at `/aBout`. Two exact rows at `/Report` and `/report` do not overlap.
- A trailing capture overlaps every pattern that has an example it takes.

A method both rows list is needed too. The request that comes with an overlap is one both rows match; which one is
the implementation's choice, and the corpus gives this implementation's.

One way to decide it for two segments is to try one text of each length, from the longer text before, one character
and the longer text after, down to none. In that text, each segment's literal text stands in its place, the text of
the segment that compares exactly has the last word, and every other character is `0`, which every capture reads. If
any text matches both segments, one of these does.

A row whose pattern has one of the first three defects of section 3.4 matches nothing, so it is in no overlap.

### 6.2 Reserved prefixes

A reserved prefix is a pattern of one or more literal segments, none of them empty. Its defects are `noSegment`,
`notLiteral` (the segment is a capture), `emptySegment` and `notPathText`, the last three at a segment's position. So
neither `/` nor `/api/` is a reserved prefix.

A path is **under** a reserved prefix when the prefix's segments are the path's first segments, whole, compared
under ASCII folding. `/api`, `/api/`, `/API/orders` and `/api/orders` are under `/api`; `/apis` is not.

A reserved prefix limits the fallback and nothing else. Rows may sit under it, and a prefix with no row under it is
not refused.

## 7. The answer

The row that answers a request, over a valid surface, is:

1. the row that matches the request, if there is one; there is at most one;
2. otherwise the fallback, if the surface has one, the method is `GET`, and the path is a path under no reserved
   prefix;
3. otherwise none.

The answer comes with the values of the row's captures (section 3.5). The fallback has none. Neither the order of the
rows nor the order of the reserved prefixes changes the answer.

## 8. The head step

The head step reads a request before its body, and answers a **matched request** or a refusal. It reads nothing else,
so a request it refuses costs no lookup. It answers for every request, whatever is in it.

What it reads is **the request as the server received it**: the method; the **target**, before anything in it was
decoded, shortened or joined; every header line, a repeated one more than once; and whether a body follows that no
header announces, as HTTP/2 and HTTP/3 allow. A host in a language with null reads a null as empty text.

What it is given besides the surface:

- the **declared hosts**, each as a `Host` header writes it, with the port where there is one. **An empty list declares
  no host, and every request is then refused**;
- a **header limit** for each class of row: a number of header lines, and a number of characters for the name and the
  content of one line together;
- whether this is a **development build**.

The rules are taken in this order, and the first that refuses gives the reason:

| | Reason | When |
|---|---|---|
| 1 | `notOriginForm` | the target does not begin with `/` |
| 2 | `encodedSlash` | the path holds `%2F` |
| 3 | `dotSegment` | a segment of the path is `.` or `..`, each dot written plainly or as `%2E` |
| 4 | `backslash` | the path holds `\` or `%5C` |
| 5 | `nul` | the target holds U+0000 or `%00` |
| 6 | `overlongEncoding` | the target holds the start of an overlong form (section 8.1) |
| 7 | `malformedEncoding` | the path holds a `%` that two hexadecimal digits do not follow |
| 8 | `hostNotDeclared` | the host is not one that is declared (section 8.2) |
| 9 | `noRow`, `methodNotAnswered` | no row answers (section 8.3) |
| 10 | `bodyNotTaken` | the row's body limit is zero, and the request has a body or may have one (section 8.4) |
| 11 | `tooManyHeaders` | the request has more header lines than the class allows |
| 12 | `headerTooLarge` | a header line has more characters than the class allows |

Hexadecimal digits are read in either case.

### 8.1 The target

The **path** of a target is what comes before its first `?`, or all of it. The path alone is matched. **A match does
not read the query, so there is no rule about it here, a repeated key included**; one belongs to the change that first
lets a row declare a parameter read from the query.

A hostile target is **refused, and never repaired**. Nothing is decoded, shortened or joined and then matched, because
what is matched would then not be what is served. Rules 2, 3, 4 and 7 read the path, where the character would change
how the path divides or what a value is: `/orders?next=%2Fhome` is an ordinary request. Rules 5 and 6 read the whole
target: no reader needs either.

An **overlong form** is a character written in more bytes of UTF-8 than it needs. It is found by its first two bytes,
percent-encoded one after the other:

| First byte | Second byte |
|---|---|
| `C0`, `C1` | `80` to `BF` |
| `E0` | `80` to `9F` |
| `F0` | `80` to `8F` |
| `F8` | `80` to `87` |
| `FC` | `80` to `83` |

What is not refused, and is matched as it was sent: a repeated `/`; a dot at the end of a segment; any other
percent-encoding, bytes that are not UTF-8 among them; and text encoded twice, so `%252F` is the text `%2F` encoded. A
path that holds `#` is not a path, and no row answers it. Literal text of a pattern that a client would percent-encode
is written percent-encoded in the pattern.

### 8.2 The host

A request has exactly one header line named `Host`, its content is not empty, and it equals a declared host under ASCII
folding. The whole of it is compared, port included. Header names are compared under ASCII folding, everywhere.

### 8.3 The row

The rows that exist in a development build only are **left out in any other build**, before anything is matched. What
is answered, the reason and what the client is told are then those of a surface that never had them.

The row is the answer of section 7 to the method and the path, with one rule more. **The fallback does not answer for a
path that spells a reserved prefix in another way.** The path and the prefixes are compared once more with every
percent-encoded ASCII character written plainly, and where the path is then under a prefix, the fallback does not
answer. So `/%61pi/x` is not answered with a document where `/api` is reserved. A row under the prefix is not found by
that spelling either: `/%61pi/orders` is `noRow` where `/api/orders` is a row.

Where nothing answers, the path is asked for under every other method. If nothing answers under any, the reason is
`noRow`. Otherwise it is `methodNotAnswered`.

### 8.4 The body

A request has a body, or may have one, when it has a `Transfer-Encoding` line, whatever that says; or a
`Content-Length` line whose content is not one or more `0`s and nothing else; or a body that no header announces. A
row whose body limit is zero refuses it here, before anything of it is read.

A row whose limit is not zero refuses nothing here. The body is counted as it is read (section 12.2), because a length
that was announced is not the length that arrives.

## 9. The admission step

The admission step takes a matched request, and only a matched request. The host supplies five **stages**, each of
which may look something up. **It supplies no order.** Its functions are asked in this one, each once at the most, and
none after a refusal:

| | Stage | Asked when | It answers | Refused with |
|---|---|---|---|---|
| 1 | identify | always | a principal; anonymous; or that what was presented is not good | `credentialRefused`, where the row is not public |
| 2 | cross-site check | the class and the method call for it | whether the request came from a site the application does not trust | `crossSite` |
| 3 | narrow | there is a principal | the principal's scope on this row, within what the principal is granted | |
| 4 | admit | the row is not public | admitted; needs approval; or refused | `notAdmitted` |
| 5 | flood limit | the row has a flood limit | whether the caller is within it, this request counted | `floodLimitReached` |

- An **anonymous** caller has no scope. In the place of stage 4, a row that is not public refuses one with
  `notIdentified`, and the stage is not asked.
- A request that presents no credential is anonymous. One whose credential is **not good** is refused with
  `credentialRefused` by a row that is not public, and no other stage is asked. On a **public** row it is anonymous
  too: every later stage is asked, or not, as for a request that presented none, and the caller served is anonymous.
  Such a caller has no scope, so no replay record is kept for its call, and the call may run twice if it is sent again
  (section 11).
- On a public row, what serves the request cannot tell a credential that was not good from none, since the caller is
  anonymous either way. A host that wants to act on a bad credential there, for example to clear the cookie of a
  session that has ended, notes it in its own identify stage. Section 16 is such a stage.
- Stage 4 is asked with the scope stage 3 answered. Nothing later sees another.
- A request that **needs approval is counted by stage 5 first**. The verdict is that approval is needed only where the
  caller is within the limit.
- A stage that fails gives no verdict, and the request is not served. What it is answered is in section 12.5.

The **cross-site check** is called for by the row's class and the method. It is the library's table, not the host's:

| Class | Called for by |
|---|---|
| API | every method but `OPTIONS` |
| page, asset | `POST`, `PUT`, `PATCH`, `DELETE` |
| inbound | no method: the caller is another system, and is identified by what it presents |

`OPTIONS` never calls for it, since a browser asks with it before a call from another site, and it changes nothing.

### 9.1 The verdict

- **Serve**, with an **admission**: the caller, with the scope if there is a principal, and the matched request, with
  its row and its captured values. Nothing but this step makes one. What serves a row takes an admission as its
  argument, so it cannot be called for a request nobody decided. An implementation gives no other way to make one: no
  constructor, no copy with a change, no reading back from text.
- **Needs approval**, with the principal, the scope, the requirement and the matched request. It admits nothing. What
  asks for the approval is the application's (section 12.5).
- **Refused**, with a reason and what the client is told.

## 10. What a refusal tells

A refusal has a **reason**, for the application, and what the client is **told**. Both sets are closed, and neither
holds any text of the request. Section 12.3 has the response that says each. The last four reasons are given while a
request is served, and never by a decision.

| Told | Status | Reasons |
|---|---|---|
| `badRequest` | 400 | rules 1 to 8 of section 8 |
| `notFound` | 404 | `noRow` |
| `methodNotAllowed`, with the methods | 405 | `methodNotAnswered` |
| `bodyTooLarge` | 413 | `bodyNotTaken`, `bodyPastLimit` |
| `headersTooLarge` | 431 | `tooManyHeaders`, `headerTooLarge` |
| `signIn` | 401 | `credentialRefused`, `notIdentified` |
| `forbidden` | 403 | `crossSite`, `notAdmitted`, `notVerified` |
| `tooManyRequests` | 429 | `floodLimitReached` |
| `timedOut` | 503 | `timeLimitReached` |
| `failed` | 500 | `servingFailed` |

What is told follows from the reason and the row's exposure, and from nothing else:

- a refusal **by a row of a development build** tells `notFound`, whatever its reason;
- the methods told with `methodNotAllowed` are those under which a row that is not of a development build answers the
  path, the fallback's `GET` among them. Where there is none, `notFound` is told.

## 11. The replay record

A client that lost a reply sends its call again. A **replay record** is what a host keeps of the call, so that the
handler does not run a second time and the client is given the first reply. A host keeps records for the calls it
chooses, or for none.

### 11.1 The key, the scope and the digest

A client gives a call a **key**, and sends the same key with every attempt of that call and of no other. A key is 1 to
256 characters, each an ASCII letter, a digit, `-`, `.`, `_` or `~`. Any other text is **no key**: it is not trimmed,
cut or folded into one.

A record is kept under a **scope** and a key. The scope is a text that names the caller. A text that holds no character
above U+0020 is no scope. Scope and key are two fields and each compares exactly; a host never joins them into one
text, because two pairs can join into the same one.

- **Two callers never have one scope.** If they had, one could be answered with the other's reply. A host that makes a
  scope from parts, such as a tenant and a user, writes them so that no two callers get the same text.
- **A caller nobody identified has no scope**, so no record is kept for it, and its call is served as one with no key.
  A host does not give such callers a scope they share.

A record holds a **digest** of the call, by which a key that is used for another call is noticed. It is the SHA-256 of
the bytes of three parts, one after the other, each with the number of its bytes before it in eight bytes, the high
one first:

1. the 14 bytes of the ASCII text `route-replay-1`;
2. **what is called**, a text: two bytes for each of its UTF-16 code units, the high one first;
3. **the arguments**, as bytes.

A digest is written as 64 characters, each a digit or `a` to `f`, and any other text is no digest. The lengths make the
parts distinct: `orders.plac` with `e{}` and `orders.place` with `{}` give different bytes.

The caller of this step supplies the arguments in **one canonical spelling**. The same arguments with a space more are
other bytes, and a retry spelt so is refused as another call. Whatever the handler reads of a request that can change
what it does is in what is called or in the arguments, the captured values among them.

### 11.2 The states

For a scope and a key there is no record, or one of:

- **in flight**: the digest, the attempt that was told to run, its **deadline**, and the instant the record **ends**;
- **stored**: the digest, the reply, and the instant the record ends.

An **attempt** is an identity a store gives a begin. No two begins are ever given the same one, a begin of another key
or after a restart included. A count kept in the record does not do: it starts again when the record goes.

Every act is given the instant it happens at. **A record has ended when that instant is at its end or after it**, and
is then as no record in every rule below. So a store may remove one that has ended, or leave it, and no answer differs.
In the same way an attempt is past its deadline at the deadline itself.

An instant that lies a time after another is their sum. A time below zero is taken as zero, and a sum past the last
instant a host can hold is that instant. A record whose time is zero has ended as soon as it is made, and protects
nothing.

### 11.3 Begin

Begin is given the digest, a new attempt, the time an attempt has, and two choices of the caller: what to be told
**while the first attempt is in flight**, and what follows when an attempt is **overdue**. Neither has a default.

The first rule that applies gives the answer. Only the first of them changes the record.

| | What is found | Answer |
|---|---|---|
| 1 | no record, or one that has ended | `run`: the record is now in flight, by this attempt under this digest |
| 2 | a record with another digest | `otherCall`: the key was used for another call |
| 3 | a stored reply | that `reply` |
| 4 | an attempt in flight, past its deadline | `outcomeUnknown` |
| 5 | an attempt in flight | `wait` or `inFlight` (refused), as the caller chose |

The handler runs on `run` and on no other answer. The digest is compared before the state is looked at, so another
call is never told to wait. `wait` is an answer: nothing here sleeps or asks again, and a caller that waits begins
again later.

The deadline is the time of the begin and the time an attempt has. When the record ends is the choice for an overdue
attempt, and it is written in the record, so that two hosts that choose differently agree about one record:

- **run again**: the record ends at the deadline. The next begin is told to run, whatever its digest. A handler that
  is still running then has a second one beside it.
- **outcome unknown**, for a time: the record ends that much later than the deadline. Until then each begin with the
  same digest is told `outcomeUnknown`, and one with another digest `otherCall`. The first attempt can still complete
  or abandon, and that settles it. If it does neither, the record ends, and the next begin is told to run. This time,
  like the time a reply is kept, is chosen to be longer than a client goes on sending the call.

### 11.4 Complete and abandon

An attempt **holds** the record where it is in flight by that attempt and has not ended.

- **Complete** gives a reply and the time to keep it. Where the attempt holds the record, the record is now stored,
  with that reply under the digest of the begin, and ends that time later.
- **Abandon** leaves no record, where the attempt holds it.

Each answers `held` or `notHeld`. **On `notHeld` nothing changed.** An attempt whose record ended and was then begun by
another neither stores its reply over the other's record nor clears it. A second complete is `notHeld` too, and the
first reply stands.

A handler that answered a failure has answered, and that is a complete: the client is given the same failure again.
**Abandon is only for a handler that had no effect.** The next attempt runs at once, so an abandon after an effect
makes the effect happen twice.

### 11.5 The order of a host's acts

1. The decision serves the request. A stored reply is given with no other check, so begin comes after admission. It is
   also what was answered then: where a caller's grant has narrowed since, it may hold more than a run would answer now.
2. The key, the scope and the digest are read. A call with no key, or from a caller with no scope, runs with no record.
3. Begin.
4. On `run`, the handler; then complete with what it answered, or abandon; and then the reply is sent. On `notHeld`
   the reply is still the answer to this client, and the host notes that the attempt was late.

A store may fail. **A begin that did not answer is never a run**; if it was recorded all the same, the record ends as
one of a stopped attempt does. After a complete that did not answer, the reply may be kept or not, and the host does
not abandon.

### 11.6 The store

A store applies the rules of 11.3 and 11.4 to the record under a scope and a key, and each act is **atomic**: no other
act on that record comes between its reading and its writing. A store that reads and then writes tells two begins that
come together to run, and lets a late act write over a later attempt's record.

The store in memory does not survive its process, and is not shared with another. It removes records that have ended,
and has **no limit** on those that have not. A client chooses its keys, so a host limits how many calls it makes.

### 11.7 What this does not do

**A process can stop between a handler's effect and its complete.** The record is then in flight, and nothing in it
says whether the effect happened. Run again risks that it happens twice. Outcome unknown risks that the call stays
unanswered, though it may have had its effect, or none. A handler closes this only by making its effect and the record
one transaction, or by noticing its own effect.

A key protects a call for as long as its record lasts. A call sent again after the end runs again.

## 12. Serving

Serving takes a request from a server, decides it by sections 8 and 9, runs the handler of its row **on a verdict to
serve and on no other**, and answers one response. It is given a valid surface whose rows each have a handler, the
head step's rules, the stages, and what an application does when an approval is needed, when a request has ended, and
when something raised.

### 12.1 What a server hands over

- The **head** of section 8, as the server received it.
- A function that **reads the next piece** of the body, and answers the piece, or that the body has ended. It hands over
  what arrives and does not count it. A piece may be empty. Its bytes stay as they are until the next is asked for, so
  what keeps them longer copies them.

A server is answered a **response** and writes it. How a body is framed, compression, and closing a connection are the
server's.

### 12.2 The body

A handler is given a **reader** and reads the body if it wants it, one read after another. A read answers a piece, that
the body has **ended**, or that reading has **stopped**.

- The row's body limit counts the bytes that came, and never what a header announced. A piece's length is compared with
  what is left of the limit and then taken from it, so nothing is added up and nothing wraps, up to a limit of 2^64 - 1.
- A body as long as the limit is within it. **The piece that goes past the limit is not handed on, in whole or in
  part**, and the request is refused with `bodyPastLimit` at that moment, whatever the handler does next. The pieces
  before it have been handed on.
- Under a limit of zero an empty piece is handed on, and one byte refuses the request. That is a body no header told
  of; one that a header told of is refused by section 8.4.
- Once a request has been answered, whether by its handler, by the time limit or by a refusal, a read answers that
  reading has stopped, and the server is asked for nothing more. After the end, a read answers the end again.
- A body that nobody reads is not read. What a server does with the rest of it is the server's.
- Where the server fails to read, the read fails in the handler with what the server said.

### 12.3 The response

A response is a **status**, a list of **header lines**, and a **body**: either bytes, or a function that **pushes**
pieces.

- A status is from 200 to 599. The name of a header line is one or more of the letters, the digits and
  ``!#$%&'*+-.^_`|~``, and its content holds no carriage return, no line feed and no U+0000. A handler's response that
  breaks a rule is not written: the request is refused with `servingFailed`. So text from a request that a handler puts
  in a header cannot begin another header.
- A body that is pushed is run by the server, after it has written the status and the headers. The function is given
  one to send a piece with, which answers whether the client is still there, as far as the server has said. **After it has
  answered that the client has gone, nothing more is sent**, and it answers the same again.
- **A function that pushes is run only once its response has been begun**: the status and the headers were sent, and the
  client was still there. Where nothing is written, or the response has no body, it is not run. So it opens what it needs
  itself, and a handler leaves nothing open for it to release.
- `HEAD` is a method like the others here, and its handler answers as for any. Its response is written without its body,
  and so a body that is pushed is not run. That is the server's part.

**What a server makes of a response** is the same for every server, and the library answers each of these as a function:

- **The lines that are the server's.** `Content-Length`, `Transfer-Encoding` and `Connection` are the server's to write, and
  such a line of a response is dropped. Their names are compared without regard to ASCII case.
- **Whether there is a body.** A response to `HEAD`, or with the status 204, 205 or 304, has none. The method is compared with
  regard to case.
- **The length that is said.** A body of bytes has its length said, zero too. One that is pushed has none. Of the responses
  with no body, one with the status 205 says zero, and one to `HEAD` says the length of the bytes its handler gave, if there
  are any and the status is not 204. No other says a length.

These rules leave out `CONNECT`, which no row takes: HTTP gives a response to it from 200 to 299 no body and no length.

A **refusal** is answered with the status of section 10 and no body. `methodNotAllowed` has an `Allow` line, which lists
the methods told, separated by a comma and a space. No other refusal has a header line. So a 401 has no
`WWW-Authenticate` line: which scheme a client is asked for is not known here.

### 12.4 Handlers and their rows

A **binding** names a row by its kind, which holds its methods and pattern, and gives it a handler. No two rows of a
valid surface have equal kinds. A binding says one of three forms, *typed*, *program* or *raw*, which is data for
whoever reads the table and changes nothing in how a request is served. The binding of an inbound row has a **verifier**
too.

A surface can be served when its bindings have no fault. Every fault is told, in this order:

1. `noHandler`, for each row that no binding names, by row;
2. for each binding, by binding: `noSuchRow`, where it names no row; then `noVerifier`, where it is of an inbound row and
   has none, or `verifierNotInbound`, where it has one and is not;
3. `secondHandler`, for each binding that names a row an earlier one names, with the first that does.

### 12.5 The order

1. The head step. Where it refuses, that is answered.
2. The row's time begins (section 12.6). Where it is zero, it is over, and nothing is asked.
3. The admission step. Where it refuses, that is answered.
4. Where approval is needed, the application's function is asked, with the approval, and what it answers is the
   response. The handler does not run, and the body is not read. On an inbound row the approval is asked before the
   body is read or verified, so a request that needs approval is answered without its bytes being read.
5. For an inbound row, the whole body is read under the limit, and the verifier is asked, with the admission and the
   bytes. A verifier that does not verify them refuses the request with `notVerified`.
6. The handler is given the admission and the reader, and what it answers is the response. After a verifier, what it
   reads is the bytes that were verified, as one piece, and then the end.

**A request has one end**, which is the first of these to come: a response, a refusal, `bodyPastLimit`,
`timeLimitReached`, a failure, or that the request was cancelled from outside. What comes after it changes nothing and
is not told.

Where a stage, the function that asks for an approval, a verifier or a handler **raises**, or cancels itself, the request
is refused with `servingFailed`. What was raised is given to the application and is not in the response.

A request that is **cancelled from outside**, as where its client has gone, is answered nothing.

### 12.6 The time

The row's time limit is counted from the match of the row to the answer. It covers the stages, the function that asks for
an approval, the reading of the body, the verifier and the handler. It does not cover the writing of the response, so
not a body that is pushed either.

When the time is over the request is refused with `timeLimitReached` **at that moment**, whether or not what runs has
looked at its cancellation. What runs is asked to stop. Code that does not look at that runs on, with nothing to read and
with an answer that goes nowhere. An effect it has after the refusal it still has.

A time limit of 4294967295 milliseconds may be taken as one millisecond less.

### 12.7 What is noted

Each request is noted once, after its end, with: the row; the verdict; how it ended, which is *answered*, *refused* with
the reason and what was told, or *cancelled*; and the time taken until then. It holds no text of the request, and nothing
that was raised.

- The row is the one that matched. A refusal by rules 10 to 12 of section 8 names it too, and one by an earlier rule
  names none.
- There is no verdict where the request ended before there was one.

What takes the note cannot change the response or hold it back: nothing waits for it, and where it raises, that is
dropped. The same holds of what is given a failure.

### 12.8 What this does not do

- It does not note how the writing of a response went. A failure in a body that is pushed is the server's to report
  (section 13.4).
- It does not stop code that does not look at its cancellation, and does not count how much of it runs.
- It does not limit how many requests are served together, or how many notes wait for something that never takes them.
- A body that is pushed does not read the request's body: the request has been answered, so its reader has stopped.

## 13. The adapter for Kestrel

`Fuaran.Route.AspNetCore` is a second package. It hands serving (section 12) the requests that Kestrel, the web server of
ASP.NET Core, receives, and writes the responses. **It decides nothing**: who is served and what is refused is sections 8 to
12, and the limits of the server. What is said here of the server was seen on ASP.NET Core 10.0.16, over HTTP/1.1 and, where
it is named, over HTTP/2 without TLS. HTTP/3 and TLS were not tried.

### 13.1 The request

- The **target** is the server's raw target: the text of the request line, or `:path` in HTTP/2. It is never made from the
  path the framework gives a handler, which was decoded and shortened. So what stands in front of the adapter and rewrites
  the path, the path base or the query changes nothing in what is matched.
- Every **header line** is handed over, a repeated one as many times as it came, in the order it has within its name. Lines
  of one name stand together. **The order between names is the server's**, and no rule of section 8 reads it. The
  server writes a name it knows in its usual case, and takes spaces from the ends of a content. It gives a
  `Content-Length` as the number it read, so `000` and `+0` are handed over as `0`.
- A request with both `Transfer-Encoding` and `Content-Length` is handed over with the first, and with the second named
  `X-Content-Length`. So a body is announced, and section 8.4 holds.
- In HTTP/2 the authority is handed over as the `Host` line, and a cookie sent in parts as one line, joined by `; `.
- A body follows that no header announces, as section 8 has it, where the server says that the request can have a body and
  there is neither a `Content-Length` nor a `Transfer-Encoding` line. Over HTTP/1.1 that cannot be.

### 13.2 What the server refuses itself

These do not reach the adapter. The server answers them, nothing is noted of them (section 12.7), and what they are told is
the server's:

- a target that does not begin with `/`, with these exceptions, which come through and are refused as `notOriginForm`: the `*`
  of `OPTIONS`; and over HTTP/1.1 the host of `CONNECT`, and `http://` or `https://` with the authority the `Host` line has;
- a target with U+0000 in it, or with `%00` in its path, and one with `#` in it;
- over HTTP/1.1, a request with no `Host` line or with two, or whose host is not written as a host. A request of HTTP/1.0
  with no `Host` line does come through, and is refused by section 8.2;
- a length of a body that is not one number, two lengths, and a `Transfer-Encoding` that is not `chunked`;
- a method that is empty, and header lines or a request line past the limits of section 13.6.

Every other hostile target of section 8.1 comes through as it was sent, and the head step refuses it. The tests name the
requests of the corpus that the server answers, one by one, and fail where one more or one fewer is.

### 13.3 The body

**The server's own limit on a body is turned off** for each request that reaches the adapter, and the row's limit is the only
one. A body is read when the handler reads it and not before.

What is left of a body when a request has been answered is the server's. Over HTTP/1.1 Kestrel reads on for up to five
seconds, so that the next request on the connection can be found, and drops what it reads. Where the body has not ended by
then it ends the connection. The rest of a body is never read as a request.

Where the server cannot read a body, because its framing is broken or it comes too slowly, the read fails in the handler,
and the request is refused with `servingFailed` unless the handler takes the failure. **A client can cause that at will.** Where
the framing is broken, the read fails up to five seconds later than the server found it: a body that broke off because the
client has gone fails in the same way, and only then is it known which it was. The row's time goes on meanwhile.

A client that has gone, or that has ended its half of the connection, cancels its request. Nothing is written, and the
application is told of no failure.

### 13.4 The response

- Bytes are written once. Where the body is pushed, the status and the headers are written first, and
  each piece is **flushed before its push answers**. So a client that does not read holds the function that pushes. How
  long it may do so is the server's: its least rate of reading, 240 bytes a second where nothing sets another. A piece of
  no bytes writes nothing, and answers as any other whether the client is there.
- **A push that answers that the client is there says that the server took the piece**, and that it had not said that the
  client is gone. It does not say that the client has the piece. The server finds a client gone some time after it went, and
  says so a moment after it has let go of the push that waited, so some pushes can answer that the client is there when it is
  not. What they gave is dropped. **An answer that the client has gone is final.** A function that must know that a piece came
  has the client say so in another request.
- Which lines are dropped, whether there is a body and which length is said are the rules of section 12.3. Every other header
  line is written as it was given, one with an empty content too.
- **A length that was set before the table's response is not kept**, as by what stands in front. Where the rules say none, none
  is said.
- A header line that the server refuses, as one with a character outside ASCII, makes the response a 500 with none of the
  handler's lines. The application is told as of a failure. The note (section 12.7) had been made, and says *answered*.
- Where a function that pushes **raises**, the connection is ended, or in HTTP/2 the stream, without the end of the body, so
  that the client does not take what came for the whole. The application is told as of a failure.

### 13.5 The register of pushed responses

A pushed response is registered before anything of it is written, and taken off when it has ended. **A register is one value: it
keeps the streams and knows what each is closed by.** A host cannot give the one without the other, and one whose streams
nothing closes says so. A register is asked twice:

1. It **begins** each request just before identify is asked, with the head.
2. It **registers** the stream, where the request is answered with one, with the principal that identify answered and what ends
   the stream. It answers what takes the stream off, or **refuses** it.

What a stream is closed by is no part of the decision: the request has been admitted.

- **A closed stream** is ended as one whose function raised: its client is told that the body did not end. A push that waits
  is ended, and it and every later one answers that the client has gone. That holds from the close on, with no piece between
  that is answered otherwise, since it is the adapter that closes and not the server that finds out (section 13.4). The
  function that pushes is told at its next push and not before.
- **What closes a stream can have closed between identify and the registration**, as where a session ends. The register then
  refuses the stream. One that can look the session up does so once the stream is registered. One that cannot notes at the first
  step what has been closed until then. Where a stream is refused, nothing of the response is written, not even a status, and
  the connection is ended. The function that pushes is not run (section 12.3). It is not run either where the stream is
  closed, or the client goes, after the registration and before the status and the headers were sent.
- The register in memory closes by a **key**, which the host makes from the head and the principal, or none. Closing a key
  closes every stream under it. It keeps the last keys that were closed, as many as it was told to. It refuses a stream whose key was
  closed since its caller was identified, and also one with a key where it no longer knows. It holds the streams of
  one process.
- Where either step raises, or making the key does, the request is answered as a failure.

### 13.6 The start

An application is given a **posture**, and there is no default: *production behind a proxy*, *production with no proxy*, where
its clients connect to it directly, or *development*. It does not start, and is told every one of these that holds:

1. the server is not Kestrel, since no other is known to hand over the target as it was received;
2. .NET or ASP.NET Core is older than 10.0.16;
3. the posture is production behind a proxy, and the framework's `ForwardedHeadersOptions` name no address or network beside
   the entries they have when nobody sets them, which are those of the local machine;
4. the posture is production with no proxy, and those options name any header to read (`ForwardedHeaders` is not `None`),
   since a client could then say who it is. Which proxies they trust is not looked at. The framework's own switch,
   `ForwardedHeaders_Enabled` in the configuration, which the variable `ASPNETCORE_FORWARDEDHEADERS_ENABLED` sets, is seen
   here: it names two headers and trusts every peer;
5. a limit below is not above zero;
6. the server takes fewer header lines than a class of row allows (rule 12 of section 8), or fewer bytes of them than one line
   of the most characters can have. That is counted as three bytes for each character, and 32 for the line.

| Limit | Default |
|---|---|
| header lines of a request | 100 |
| bytes of all header lines together | 32768 |
| bytes of the request line | 8192 |
| time a connection stays open with no request | 130 seconds |
| time the header lines may take to come | 30 seconds |

They are set on the server for every connection, over what the application set. The bytes are counted over all lines, so
several lines that the head rules allow one by one can still be refused by the server.

In development rules 3 and 4 are left out. A warning at start says that which peers may say who a request is from was not
checked, and that it may be any of them.

### 13.7 Where it stands

The adapter is **the end of the pipeline**. What is added after it does not run, endpoints of the framework included, and a
request that no row answers is given the refusal of section 10.

What stands in front runs first, and may answer a request itself, so that no row of the table is asked. It can compress a
response, add header lines, and set the address and the scheme from forwarded headers. It can also change the method and the
header lines, and then those are what is decided. It cannot change the target.

### 13.8 What this does not do

- It does not check that forwarded headers are used behind a proxy, only that the addresses to trust are set.
- Rules 3 and 4 of section 13.6 read the `ForwardedHeadersOptions` in the application's services, once, when the table is
  mounted. They do not see options handed straight to `UseForwardedHeaders`, options changed later, other code in front that
  sets the address or the scheme, or a stage that reads a forwarded header itself. Nor can they tell that a proxy stands in
  front of an application that says there is none.
- It does not limit how many streams are open. A server that stops waits for them, as for any request.
- It does not hand a stage the address of the client. A host reads it from the framework.

## 14. The corpus

Each file is a JSON object with `kind`, `description` and `vectors`.

- `patterns.json`: a `text`, and the `pattern` it reads as or the reason it is `refused`. A segment is
  `{"literal": …}`, `{"before": …, "name": …, "reads": …, "after": …}` or `{"trailing": …}`.
- `requests.json`: a valid `surface`, and `requests`, each with the position of the `row` that answers or null.
- `refusals.json`: a `surface`, the condition on raw rows, and every refusal in order; none where it is valid.
- `heads.json`: a valid `surface`, the head step's `rules`, and `requests`, each with the `row` that answers and its
  `captures` as pairs of a name and a value, or with the reason it is `refused` and what is `told`. `allowed` lists the
  methods told.
- `decisions.json`: a valid `surface`, the `rules`, a `request`, what the `stages` answer, the `calls` in order, and
  the `verdict`. A stage that is left out must not be asked.
- `servings.json`: as `decisions.json`, with the pieces of the `body` as text, whether the verifier answers that they are
  `verified`, and what the `handler` does; then, of the handler that `ran`, its row, the caller and the pieces it `read`;
  the `response`, with its `status`, its `allow` line and its `body`; and the `record` of section 12.7. A handler that
  `reads` or `ignoresTheBody` answers 200 with the text it read; one that `raises` raises; and one that `runsOutOfTime`
  does nothing while the row's time passes. A verifier that is left out must not be asked. The application answers an
  approval with 202 and the text `asked`.
- `bindings.json`: a valid `surface`, the `bindings`, each with its row's kind, its `form` and `verifier` where it has one,
  and the `faults` in order; none where the surface can be served.
- `replays.json`: a list of `acts` on replay records, each `at` a number of milliseconds, with its `answer`. Numbers
  name attempts, and an attempt that was not told to run holds nothing. A digest is that of its `call`, with no
  arguments. An act is on the scope `ann` and the key `k-1` where it says no other. Times are in milliseconds.
- `replay-digests.json`: what is `called`, the `arguments` as bytes in hexadecimal, and the `digest`.
- `replay-keys.json`: a `text`, and whether it `isKey`.

A surface's patterns are in the text form, or, where the text form cannot say one, a list of segments. A row leaves
out a `bodyBytes` of zero, a `flood` limit it does not have, a `timeMilliseconds` of 1000, and `developmentOnly` where it
is false. The schema versions are left out, since they change no answer here.

A request leaves out its `headers` where they are one `Host` line that says `app.example`, and `unannouncedBody` where
it is false. A null in it is a null.

## 15. The loopback

`Fuaran.Route.Testing` is a third package, for tests. It is an `IHttpTransport` of `Fuaran.Transport` that serves a table in
process. **It decides nothing**: it makes a request of section 12.1 from what a client sends, gives it to serving, and makes
what the client is answered from the response.

### 15.1 The request

- **A fragment is not sent**: the first `#` of an address and all that follows it are left out before anything else is read,
  as every client does. That holds for every address, whatever it begins with. An escaped `%23` stays.
- The **target** is what is left as the client wrote it, and nothing in it is decoded, shortened or joined. An address that
  begins with `http://` or `https://`, in either case, has its authority up to the first `/` or `?`, and the target is all
  that follows. Where that does not begin with `/`, as after `http://app.example`, a `/` is put before it, as every client
  does. Any other address is a target as it stands, `//b` and one of another scheme among them.
- The **host** is, in this order: the `Host` lines of the request, however many; else the authority of the address, without a
  user and without the usual port of its scheme; else the host the test names; else there is no line. An added line stands
  first.
- The other **header lines** are given as the client wrote them, in their order. **The spaces and tabs at the ends of a
  content are taken off**, of a `Host` or a `Content-Length` line too, and none inside it, as Kestrel takes them off before
  it hands a line over (section 13.1). So a content of nothing else is handed over empty.
- A **body** that the client gave and that no `Content-Length` or `Transfer-Encoding` line announces is announced by a
  `Content-Length` line, which is added last. A `Content-Length` line that says another length than the body has is an
  error of the client, and the call raises.
- A body comes in pieces of at most 16384 bytes, each in the same bytes as the one before it (section 12.1).
- A test can change the request last, as it is given to the table. So it can send what a client cannot say: a body in other
  pieces, one that no header announces, a wrong length, no host, a `#` in the target, or spaces at the ends of a content.

### 15.2 The response

- Which lines are dropped, whether there is a body and which length is said are the rules of section 12.3. Every other header
  line is given as the handler wrote it, and a length is a `Content-Length` line, which is added last.
- **The spaces and tabs at the ends of a content are taken off**, and none inside it. Kestrel writes them, and a client of
  HTTP/1.1 takes them for no part of the content.
- A header line with a character that is neither a tab nor from U+0020 to U+007E makes the response a 500 with none of the
  handler's lines, as Kestrel does (section 13.4). The application is told as of a failure.
- A function that pushes is run once the response has been begun. **One piece waits for the reader, and the next push is held
  until the reader has taken it.** A piece of no bytes is not handed on, ends nothing and is not held.
- Where the function raises, the reader is given what was pushed and then an error, never an end. The application is told what
  was raised, and the client is not.
- A client that abandons the stream, or that cancels a read or a call, has left. A push that waits ends, and it and every
  later one answers that the client has gone.
- A member that reads a whole body answers when the body has ended, so it never answers for one that does not end.
- Text is decoded over the whole of a body, so a character that two pieces share comes whole, with the second.

### 15.3 What this does not do

- **It is no web server and exercises no parser of one.** What section 13.2 says that Kestrel refuses comes through here, and
  is refused by the table or is served. A `Host` line with a space inside it, for one, is refused here by the table and there
  by the server. Kestrel also groups the header lines of a request by name; here they stay in the order they were sent in.
- It is not the client's own transport either, which may change an address before it sends it. The base library's client
  removes dot segments and joins a path to its base address, and takes `//b` for a host.
- It adds no `Date`, `Server` or `Transfer-Encoding` line.
- It has no register of pushed responses, so none is closed by a key.
- It tells a push that the client has left from the moment it left. Over a socket some pushes can be answered otherwise first
  (section 13.4).
- It has no least rate of reading. A reader that stops and does not leave holds the function that pushes for ever.
- It answers as over HTTP/1.1. Over HTTP/2 the base library's client keeps the spaces at the ends of a content.

### 15.4 The clock

`ManualTime` is the time of a host in a test. It stands still until the test moves it, and **a timer runs only while it is
moved**.

- Moving it runs what comes due by then, before it returns: in the order of the times, and in the order of creation where two
  times are one. While a timer runs the clock reads the time of that timer. Then the clock stands at the end of the move.
- A timer that is set on the way runs in the same move if it comes due in it, and one that is stopped on the way does not run.
- A wait of zero is over at the next move, which can be one of zero. The system's clock would run it at once.
- A wait that is negative or too long for the system's timers is refused, as is a move back. So is a timer that repeats, which
  the system's clock has. A disposed timer cannot be set again.
- What a timer raises is raised by the move, and the clock stands at the time of that timer. The others still wait.
- A timer can move the clock itself. The move that ran it then never takes the clock back.

## 16. Callers read from sessions

`Fuaran.Route.Identity` is an optional package. It fills the identify stage (section 9) and the register of pushed responses
(section 13.5) from the sessions of `Fuaran.Identity` and `Fuaran.Identity.AspNetCore`, seen at
their version 0.1.0. What is said here holds on Kestrel, over HTTP/1.1 and over HTTP/2 without TLS. A host in another language,
or with other sessions, that wants the same does what this section says with its own. The corpus has no vectors for it: they
would be vectors of a session store.

### 16.1 Identify

A session is presented in the cookie that the identity options name. The request's `Cookie` lines are read, and no other line.

| What is presented | Identify answers | The cookie |
|---|---|---|
| a session that somebody signed in to | the principal the application makes of its subject | is left |
| a visitor's session, which nobody signed in to | anonymous | is left |
| no cookie of that name | anonymous | |
| a session that is revoked, has expired, was idle too long or is not known, or a content that is no session's identifier | not good | is cleared |
| any of these, where the store raises | nothing: the stage fails (section 12.5) | is left |

- Where several cookies have the name, in one line or in several, **the last counts**, and the others are not looked at.
- An `Authorization` line is not read. A request that has one and no session is anonymous.
- **The stage is given no part of the server's request but its head**, and holds none. A server may use what stands for a
  request again for the next one on its connection, and a stage whose row's time is over can still be running then.

### 16.2 The cookie

The response to a request whose session is not good clears the cookie, with the name, the path and the attributes it was set
with. That does not depend on the row or on the status: a public row that serves the request, a refusal, a failure and a
pushed response all do it. **It changes no verdict.**

- A request that the head step refuses, or whose row's time is over before the stage answers, leaves the cookie: nothing is known
  of its session.
- A response to which a handler gave a `Set-Cookie` line of that name is left as it is.
- A response in which the package sets or clears the cookie says `Cache-Control: no-store`, and nothing else a handler gave in
  that line. Kept by a cache that several people share, it would give each of them the cookie of one, or clear theirs. A line
  that is meant for one cache alone is left.
- A clearing names the cookie and not its content. Where a browser has been given a new session since it sent the request,
  the answer clears that one. **The old session can have been good when the request was sent**: a sign-in ends the session it
  replaces, a visitor's included, and the request is read after that. The new session is still in the store, and its user
  signs in again.

### 16.3 The streams of a session

A pushed response of a caller who is signed in is registered under the session, and any other under nothing. So is one of a
principal that came from elsewhere, where a host wraps the stage.

The order is: **register, and then look the session up.** Where it has ended the response is taken off and refused, which a
client sees as section 13.5 says. Where the store raises it is taken off and the request fails. The other order would leave open
a stream whose session ended between the two.

These end every stream of a session, and no other session's:

- a sign-out, a revocation by its identifier, and the sign-in that replaces it, at once, where this process does them;
- its expiry, and its end in another process where that was not undone (section 16.7), at the next **sweep**.

A stream under no session is ended by none of them. One that a visitor opened stays open as nobody's when the visitor signs in.

### 16.4 The sweep

The package sweeps for as long as the application runs, and a host says how long it waits between two. The wait begins when the
sweep before is done, so one runs at a time. A sweep that raises is told to the host, and the next one runs.

- **A session with an open stream is counted as used at each sweep**, so it does not become idle while it is watched. It still
  expires. The wait must be well below the idle limit: a request that comes later than that limit after the last sweep finds
  its session idle, though a stream of it is open.
- A stream can stay open after its session has expired for as long as the wait and a sweep take.

### 16.5 The start

An application does not start where the sessions of `Fuaran.Identity` are registered more than once in it, or no longer are, or
where the identity library refuses the options. Options with no store, and a wait that no timer can wait, are refused before
that, where they are given.

**Identify fails where the adapter was not given the register of the same sessions**, with a failure that says so, for every
request. Served on, a sign-out would leave the streams of its session open.

**There is no second table.** The identity library can hold rules of its own by path. They are not asked: who may reach a row
is the row's requirement.

### 16.6 Signing in and out

A handler signs somebody in, or signs out, by a function of the package. **The function acts on the session of the request that
is being served**, as its `Cookie` lines present it or as an earlier call in the same request left it. It is given no session,
so a handler cannot end another by mistake. Outside a request of the application it fails.

**The handler is handed no cookie.** The package puts the line into the response as it starts, as it does where it clears one
(section 16.2): one line, the last that holds. A handler cannot leave it out, and it is not in a reply that is kept to be sent
again (section 11).

| | The sessions | Their streams | The cookie |
|---|---|---|---|
| a sign-in | a new one begins, and the one that was presented ends, a visitor's too | those of the one that ended are closed | is the new session's |
| a sign-out | the one that was presented ends, a visitor's too | its streams are closed | is cleared |
| a sign-out with no session, or one that is not good | none ends | none is closed | is cleared |
| a sign-in where the identity options cannot sign in, or of a subject that is not valid | none ends: the function fails | none is closed | is left |
| either, where the store raises | see below: the function fails | none is closed then | is left |
| a sign-in once the response has begun | none ends: the function fails | none is closed | cannot be sent |
| a sign-out once the response has begun | the one that was presented ends | its streams are closed, this one among them | is cleared by the next response |

Where the function fails and the handler lets it, the request fails (section 12.5).

- **A response that is pushed after a sign-in is the new session's stream.** One that is pushed after a sign-out is under no
  session.
- **A request that fails once somebody is signed in sets the new cookie all the same**, and so does one whose row's time is over
  by then. The store has the session, and the one before it has ended.
- **Where the row's time is over, or the client gone, while somebody is being signed in**, the act runs to its end. The
  session it made is then ended, since no browser has its cookie. The one before it has ended too, and the user signs in
  again.
- Where the store raises in a sign-out, the session has not ended. In a sign-in, the one that was presented has not ended
  either, except where it was removed and the new one could not be stored. Nobody is then signed in, and its streams close at
  the next sweep.
- The requirement of a row that signs in or out, and its defence against a request from another site, are the table's.

### 16.7 What this does not do

- It does not find out who somebody is. A handler signs in a subject that the host is sure of.
- It begins no visitor's session.
- It compares the wait between two sweeps with no limit of the identity options, since those are in the unit of their own clock.
- **It does not keep a session ended across processes.** At version 0.1.0 the identity library reads a session, decides, and
  writes it back with no condition, under a lock of its own process. In an application of more than one process over one store,
  a request or a sweep that is in flight in one can write back a session that another ended in between. A sign-out, a
  revocation or a replacement is then undone, and the session is good again.
- It does not keep one caller from waiting for another. That lock covers the store calls of every session, so a slow store makes
  every caller of the process wait.
