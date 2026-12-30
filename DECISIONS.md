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
- A capture reads one character or more, so `{x:text}` never stands for nothing, and `ab{x:text}ba` does not match `aba`.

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
