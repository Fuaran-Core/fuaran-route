# Fuaran.Route: specification

What a route table is, when it is valid, and which row answers a request, stated so that a host in any language
can implement it. `corpus/` holds the vectors an implementation is checked against.

This version says which row answers. It does not say whether a request may be served.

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
it.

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

Limits and exposure are carried for what serves the row. They do not change which row answers, or whether two rows
overlap: a row of a development build overlaps as any other does.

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

Neither the order of the rows nor the order of the reserved prefixes changes the answer.

## 8. The corpus

Each file is a JSON object with `kind`, `description` and `vectors`.

- `patterns.json`: a `text`, and the `pattern` it reads as or the reason it is `refused`. A segment is
  `{"literal": …}`, `{"before": …, "name": …, "reads": …, "after": …}` or `{"trailing": …}`.
- `requests.json`: a valid `surface`, and `requests`, each with the position of the `row` that answers or null.
- `refusals.json`: a `surface`, the condition on raw rows, and every refusal in order; none where it is valid.

A surface's patterns are in the text form, or, where the text form cannot say one, a list of segments. Limits and
exposure are left out, since they change no answer here.
