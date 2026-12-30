(*
   Copyright 2026 Diametrical Ltd

   Licensed under the Apache License, Version 2.0 (the "License");
   you may not use this file except in compliance with the License.
   You may obtain a copy of the License at

       http://www.apache.org/licenses/LICENSE-2.0

   Unless required by applicable law or agreed to in writing, software
   distributed under the License is distributed on an "AS IS" BASIS,
   WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
   See the License for the specific language governing permissions and
   limitations under the License.
*)

/// The model of `Fuaran.Route`: patterns and their text form, rows, surfaces, the match of a request, the
/// overlap check and validation. Definitions only; what is proved about them is in `RouteTheorems.fst`.
///
/// Text is a list of UTF-16 code units (`list int`), which is what a .NET string holds, so nothing here is
/// abstract: the three capture types, the case rule and the methods are all computed. The model depends on
/// `Prims` alone, and every function is `Tot`, so each one answers for every input.
module RouteModel

#set-options "--fuel 1 --ifuel 1"

type opt (a: Type0) =
  | ONone : opt a
  | OSome : item: a -> opt a

/// UTF-16 code units.
type text = list int

(* ---- lists ---------------------------------------------------------------------------------------- *)

let rec len (#a: Type0) (xs: list a) : Tot nat (decreases xs) =
  match xs with
  | [] -> 0
  | _ :: rest -> 1 + len rest

let rec append (#a: Type0) (xs: list a) (ys: list a) : Tot (list a) (decreases xs) =
  match xs with
  | [] -> ys
  | x :: rest -> x :: append rest ys

let rec take (n: int) (xs: text) : Tot text (decreases xs) =
  if n <= 0 then []
  else
    match xs with
    | [] -> []
    | x :: rest -> x :: take (n - 1) rest

let rec drop (n: int) (xs: text) : Tot text (decreases xs) =
  if n <= 0 then xs
  else
    match xs with
    | [] -> []
    | _ :: rest -> drop (n - 1) rest

(* ---- the pattern language ------------------------------------------------------------------------- *)

/// What a typed capture reads: `text`, `integer`, `identifier`.
type capture =
  | CText
  | CInteger
  | CIdentifier

/// One segment of a pattern. `SCapture` carries the literal text before and after its capture; both empty is
/// the bare capture. `STrailing` takes the rest of the path.
type segment =
  | SLiteral : lit: text -> segment
  | SCapture : before: text -> cname: text -> reads: capture -> after: text -> segment
  | STrailing : tname: text -> segment

type pattern = list segment

/// How a row compares literal text with a request: unit for unit, or with `A`..`Z` read as `a`..`z`.
type case_rule =
  | Exact
  | IgnoreAsciiCase

let is_upper (c: int) : Tot bool = c >= 65 && c <= 90

let is_lower (c: int) : Tot bool = c >= 97 && c <= 122

let is_digit (c: int) : Tot bool = c >= 48 && c <= 57

/// ASCII folding, and no other: every unit outside `A`..`Z` is itself.
let fold (c: int) : Tot int = if is_upper c then c + 32 else c

let same_unit (r: case_rule) (a: int) (b: int) : Tot bool =
  match r with
  | Exact -> a = b
  | IgnoreAsciiCase -> fold a = fold b

let rec same_text (r: case_rule) (a: text) (b: text) : Tot bool (decreases a) =
  match a, b with
  | [], [] -> true
  | x :: a', y :: b' -> same_unit r x y && same_text r a' b'
  | _ -> false

/// The units a capture of each type reads. Digits are identifier units, and every unit is a text unit.
let reads_unit (k: capture) (c: int) : Tot bool =
  match k with
  | CText -> true
  | CInteger -> is_digit c
  | CIdentifier -> is_digit c || is_upper c || is_lower c || c = 45 || c = 95

/// Take the literal text `p` from the front of `s`.
let rec strip (r: case_rule) (p: text) (s: text) : Tot (opt text) (decreases p) =
  match p, s with
  | [], _ -> OSome s
  | x :: p', y :: s' -> if same_unit r x y then strip r p' s' else ONone
  | _ -> ONone

/// `s` is one or more units the capture reads, then the literal text `after`, and nothing else.
let rec reads_then (r: case_rule) (k: capture) (after: text) (s: text) : Tot bool (decreases s) =
  match s with
  | [] -> false
  | c :: rest -> reads_unit k c && (same_text r after rest || reads_then r k after rest)

let segment_matches (r: case_rule) (g: segment) (s: text) : Tot bool =
  match g with
  | SLiteral t -> same_text r t s
  | SCapture before _ k after ->
    (match strip r before s with
     | OSome rest -> reads_then r k after rest
     | ONone -> false)
  | STrailing _ -> false

/// What a trailing capture takes: one or more segments, and not one empty segment alone.
let takes_rest (segs: list text) : Tot bool =
  match segs with
  | [] -> false
  | [[]] -> false
  | _ -> true

let rec pattern_matches (r: case_rule) (p: pattern) (segs: list text) : Tot bool (decreases p) =
  match p, segs with
  | [], [] -> true
  | STrailing _ :: rest, _ -> (match rest with | [] -> takes_rest segs | _ -> false)
  | g :: p', s :: segs' -> segment_matches r g s && pattern_matches r p' segs'
  | _ -> false

(* ---- a path --------------------------------------------------------------------------------------- *)

/// The units a segment may hold: not `/`, which divides segments, and not `?` or `#`, which end a path.
let path_unit (c: int) : Tot bool = c <> 47 && c <> 63 && c <> 35

let rec path_units (s: text) : Tot bool (decreases s) =
  match s with
  | [] -> true
  | c :: rest -> path_unit c && path_units rest

let rec no_query (s: text) : Tot bool (decreases s) =
  match s with
  | [] -> true
  | c :: rest -> c <> 63 && c <> 35 && no_query rest

/// Divide at every `/`. The answer is never empty: a text with no `/` is one segment.
let rec split (s: text) : Tot (list text) (decreases s) =
  match s with
  | [] -> [[]]
  | c :: rest ->
    if c = 47 then [] :: split rest
    else
      (match split rest with
       | [] -> [[c]]
       | x :: xs -> (c :: x) :: xs)

/// The segments of a path: it begins with `/`, holds no `?` and no `#`, and is divided at every later `/`.
/// Anything else is not a path and matches no row.
let path_segments (p: text) : Tot (opt (list text)) =
  match p with
  | 47 :: rest -> if no_query rest then OSome (split rest) else ONone
  | _ -> ONone

let rec path_of (segs: list text) : Tot text (decreases segs) =
  match segs with
  | [] -> []
  | s :: rest -> 47 :: append s (path_of rest)

(* ---- what the captures read ----------------------------------------------------------------------- *)

type captured = {
  capture: text;
  value: text;
}

/// What lies between the text before and the text after.
let between (before: text) (after: text) (s: text) : Tot text =
  take (len s - len before - len after) (drop (len before) s)

/// The rest of the path as it was written: its segments with `/` between them.
let rest_of (segs: list text) : Tot text =
  match path_of segs with
  | [] -> []
  | _ :: rest -> rest

/// The value of each capture of a pattern, in order, for segments the pattern matches.
let rec captures (p: pattern) (segs: list text) : Tot (list captured) (decreases p) =
  match p, segs with
  | STrailing n :: _, _ -> [{ capture = n; value = rest_of segs }]
  | SCapture before n _ after :: p', s :: segs' ->
    { capture = n; value = between before after s } :: captures p' segs'
  | SLiteral _ :: p', _ :: segs' -> captures p' segs'
  | _ -> []

(* ---- the overlap check ---------------------------------------------------------------------------- *)

let before_of (g: segment) : Tot text =
  match g with
  | SLiteral t -> t
  | SCapture before _ _ _ -> before
  | STrailing _ -> []

let after_of (g: segment) : Tot text =
  match g with
  | SCapture _ _ _ after -> after
  | _ -> []

/// `n` times the unit `0`, which every capture type reads.
let rec zeros (n: nat) : Tot text (decreases n) = if n = 0 then [] else 48 :: zeros (n - 1)

/// Write `p` over the front of `s`, and `q` over its end.
let over_front (p: text) (s: text) : Tot text = append p (drop (len p) s)

let over_end (q: text) (s: text) : Tot text = append (take (len s - len q) s) q

/// The one text of length `n` worth trying for two segments: each segment's literal text in its place, the
/// first segment's written last, and `0` wherever neither says anything.
let candidate (g1: segment) (g2: segment) (n: nat) : Tot text =
  over_front (before_of g1) (over_end (after_of g1) (over_front (before_of g2) (over_end (after_of g2) (zeros n))))

/// The candidate under two case rules: the segment that compares exactly is written last.
let candidate_under (r1: case_rule) (g1: segment) (g2: segment) (n: nat) : Tot text =
  match r1 with
  | Exact -> candidate g1 g2 n
  | IgnoreAsciiCase -> candidate g2 g1 n

let longer (a: nat) (b: nat) : Tot nat = if a >= b then a else b

/// No longer text is ever needed: past this length a text that matches both segments can be shortened.
let longest_needed (g1: segment) (g2: segment) : Tot nat =
  longer (len (before_of g1)) (len (before_of g2)) + 1 + longer (len (after_of g1)) (len (after_of g2))

let rec search (r1: case_rule) (g1: segment) (r2: case_rule) (g2: segment) (n: nat) : Tot (opt text) (decreases n) =
  let c = candidate_under r1 g1 g2 n in
  if segment_matches r1 g1 c && segment_matches r2 g2 c then OSome c
  else if n = 0 then ONone
  else search r1 g1 r2 g2 (n - 1)

/// A text both segments match, if there is one.
let segment_overlap (r1: case_rule) (g1: segment) (r2: case_rule) (g2: segment) : Tot (opt text) =
  search r1 g1 r2 g2 (longest_needed g1 g2)

/// One path a pattern matches.
let rec example (p: pattern) : Tot (list text) (decreases p) =
  match p with
  | [] -> []
  | SLiteral t :: rest -> t :: example rest
  | SCapture before _ _ after :: rest -> append before (48 :: after) :: example rest
  | STrailing _ :: rest -> [48] :: example rest

/// Segments both patterns match, if there are any.
let rec pattern_overlap (r1: case_rule) (p1: pattern) (r2: case_rule) (p2: pattern)
  : Tot (opt (list text)) (decreases p1) =
  match p1, p2 with
  | [], [] -> OSome []
  | STrailing _ :: _, _ -> if takes_rest (example p2) then OSome (example p2) else ONone
  | _, STrailing _ :: _ -> if takes_rest (example p1) then OSome (example p1) else ONone
  | g1 :: p1', g2 :: p2' ->
    (match segment_overlap r1 g1 r2 g2 with
     | ONone -> ONone
     | OSome s ->
       (match pattern_overlap r1 p1' r2 p2' with
        | ONone -> ONone
        | OSome rest -> OSome (s :: rest)))
  | _ -> ONone

(* ---- rows and surfaces ---------------------------------------------------------------------------- *)

type http_method =
  | MGet
  | MHead
  | MPost
  | MPut
  | MPatch
  | MDelete
  | MOptions

let method_text (m: http_method) : Tot text =
  match m with
  | MGet -> [71; 69; 84]
  | MHead -> [72; 69; 65; 68]
  | MPost -> [80; 79; 83; 84]
  | MPut -> [80; 85; 84]
  | MPatch -> [80; 65; 84; 67; 72]
  | MDelete -> [68; 69; 76; 69; 84; 69]
  | MOptions -> [79; 80; 84; 73; 79; 78; 83]

let rec read_method_in (ms: list http_method) (s: text) : Tot (opt http_method) (decreases ms) =
  match ms with
  | [] -> ONone
  | m :: rest -> if method_text m = s then OSome m else read_method_in rest s

/// A method is read exactly, as HTTP compares it. A method outside the set matches no row.
let read_method (s: text) : Tot (opt http_method) =
  read_method_in [MGet; MHead; MPost; MPut; MPatch; MDelete; MOptions] s

let rec has_method (m: http_method) (ms: list http_method) : Tot bool (decreases ms) =
  match ms with
  | [] -> false
  | x :: rest -> x = m || has_method m rest

type matching = {
  methods: list http_method;
  path: pattern;
}

/// The closed set of row kinds. Every kind but the fallback carries the match it answers.
type kind =
  | KContract : matching -> kind
  | KSession : matching -> kind
  | KPage : matching -> kind
  | KAsset : matching -> kind
  | KFallback
  | KInbound : matching -> kind
  | KRaw : matching -> kind

let matching_of (k: kind) : Tot (opt matching) =
  match k with
  | KContract m -> OSome m
  | KSession m -> OSome m
  | KPage m -> OSome m
  | KAsset m -> OSome m
  | KFallback -> ONone
  | KInbound m -> OSome m
  | KRaw m -> OSome m

/// The case rule, stated for each kind.
let case_rule_of (k: kind) : Tot case_rule =
  match k with
  | KContract _ -> Exact
  | KSession _ -> Exact
  | KPage _ -> IgnoreAsciiCase
  | KAsset _ -> IgnoreAsciiCase
  | KFallback -> IgnoreAsciiCase
  | KInbound _ -> Exact
  | KRaw _ -> Exact

type route_class =
  | LApi
  | LPage
  | LAsset
  | LInbound

/// A row's class is a function of its kind.
let class_of (k: kind) : Tot route_class =
  match k with
  | KContract _ -> LApi
  | KSession _ -> LApi
  | KPage _ -> LPage
  | KAsset _ -> LAsset
  | KFallback -> LPage
  | KInbound _ -> LInbound
  | KRaw _ -> LApi

type requirement (a: Type0) =
  | RPublic : reason: text -> requirement a
  | RRequire : what: a -> requirement a

type flood_limit = {
  requests: int;
  window: int;
}

/// A row. Its limits and exposure decide nothing about which row answers; the request decision reads the three
/// that stand here.
type row (a: Type0) = {
  kind: kind;
  requirement: requirement a;
  body_bytes: int;
  flood: opt flood_limit;
  development_only: bool;
}

type surface (a: Type0) = {
  rows: list (row a);
  reserved: list pattern;
}

type request = {
  verb: text;
  target: text;
}

let row_matches (#a: Type0) (q: request) (r: row a) : Tot bool =
  match matching_of r.kind with
  | ONone -> false
  | OSome m ->
    (match read_method q.verb, path_segments q.target with
     | OSome v, OSome segs -> has_method v m.methods && pattern_matches (case_rule_of r.kind) m.path segs
     | _ -> false)

let is_fallback (#a: Type0) (r: row a) : Tot bool =
  match r.kind with
  | KFallback -> true
  | _ -> false

let is_raw (#a: Type0) (r: row a) : Tot bool =
  match r.kind with
  | KRaw _ -> true
  | _ -> false

(* ---- the answer ----------------------------------------------------------------------------------- *)

let rec first (#a: Type0) (p: (a -> Tot bool)) (xs: list a) : Tot (opt a) (decreases xs) =
  match xs with
  | [] -> ONone
  | x :: rest -> if p x then OSome x else first p rest

let rec count (#a: Type0) (p: (a -> Tot bool)) (xs: list a) : Tot nat (decreases xs) =
  match xs with
  | [] -> 0
  | x :: rest -> (if p x then 1 else 0) + count p rest

/// A path lies under a reserved prefix when the prefix's segments are the path's first ones, compared whole
/// and without regard to ASCII case.
let rec under (prefix: pattern) (segs: list text) : Tot bool (decreases prefix) =
  match prefix, segs with
  | [], _ -> true
  | SLiteral t :: prefix', s :: segs' -> same_text IgnoreAsciiCase t s && under prefix' segs'
  | _ -> false

let rec under_any (prefixes: list pattern) (segs: list text) : Tot bool (decreases prefixes) =
  match prefixes with
  | [] -> false
  | p :: rest -> under p segs || under_any rest segs

/// Whether the fallback may answer a request no other row matched: a GET, for a path, outside every reserved
/// prefix.
let fallback_may_answer (reserved: list pattern) (q: request) : Tot bool =
  match read_method q.verb, path_segments q.target with
  | OSome MGet, OSome segs -> not (under_any reserved segs)
  | _ -> false

/// The row that answers a request, or none.
let find (#a: Type0) (s: surface a) (q: request) : Tot (opt (row a)) =
  match first (row_matches q) s.rows with
  | OSome r -> OSome r
  | ONone -> if fallback_may_answer s.reserved q then first is_fallback s.rows else ONone

type answered (a: Type0) = {
  answering: row a;
  read_from: list captured;
}

/// The row that answers a request, with what its captures read. The row is `find`'s.
let answer (#a: Type0) (s: surface a) (q: request) : Tot (opt (answered a)) =
  match find s q with
  | ONone -> ONone
  | OSome r ->
    OSome ({
      answering = r;
      read_from =
        (match matching_of r.kind, path_segments q.target with
         | OSome m, OSome segs -> captures m.path segs
         | _ -> [])
    })

(* ---- validation ----------------------------------------------------------------------------------- *)

/// What is wrong with a pattern; each names the position of a segment.
type defect =
  | DNoSegment
  | DUnit : at: nat -> defect
  | DAfterTrailing : at: nat -> defect
  | DName : at: nat -> defect
  | DRepeatedName : at: nat -> defect

/// What is wrong with a reserved prefix.
type prefix_defect =
  | PEmpty
  | PNotLiteral : at: nat -> prefix_defect
  | PEmptySegment : at: nat -> prefix_defect
  | PUnit : at: nat -> prefix_defect

/// The closed set of refusals; each names its rows, or its prefixes, by position. `FOverlap` carries a
/// request that both rows match.
type refusal =
  | FPattern : row: nat -> what: defect -> refusal
  | FNoMethod : row: nat -> refusal
  | FNoReason : row: nat -> refusal
  | FRaw : row: nat -> refusal
  | FOverlap : row: nat -> other: nat -> witness: request -> refusal
  | FSecondFallback : row: nat -> other: nat -> refusal
  | FPrefix : prefix: nat -> what: prefix_defect -> refusal
  | FRepeatedPrefix : prefix: nat -> other: nat -> refusal

/// Defects that keep a pattern from matching anything.
let rec shape_defects (at: nat) (p: pattern) : Tot (list defect) (decreases p) =
  match p with
  | [] -> []
  | STrailing _ :: rest ->
    (match rest with
     | [] -> []
     | _ -> DAfterTrailing (at + 1) :: shape_defects (at + 1) rest)
  | g :: rest ->
    if path_units (before_of g) && path_units (after_of g) then shape_defects (at + 1) rest
    else DUnit at :: shape_defects (at + 1) rest

let pattern_shape (p: pattern) : Tot (list defect) =
  match p with
  | [] -> [DNoSegment]
  | _ -> shape_defects 0 p

let shape_ok (p: pattern) : Tot bool =
  match pattern_shape p with
  | [] -> true
  | _ -> false

let name_start (c: int) : Tot bool = is_upper c || is_lower c || c = 95

let rec name_rest (s: text) : Tot bool (decreases s) =
  match s with
  | [] -> true
  | c :: rest -> (name_start c || is_digit c) && name_rest rest

let name_ok (s: text) : Tot bool =
  match s with
  | [] -> false
  | c :: rest -> name_start c && name_rest rest

let name_of (g: segment) : Tot (opt text) =
  match g with
  | SLiteral _ -> ONone
  | SCapture _ n _ _ -> OSome n
  | STrailing n -> OSome n

let rec has_text (t: text) (ts: list text) : Tot bool (decreases ts) =
  match ts with
  | [] -> false
  | x :: rest -> x = t || has_text t rest

let rec name_defects (at: nat) (seen: list text) (p: pattern) : Tot (list defect) (decreases p) =
  match p with
  | [] -> []
  | g :: rest ->
    (match name_of g with
     | ONone -> name_defects (at + 1) seen rest
     | OSome n ->
       if not (name_ok n) then DName at :: name_defects (at + 1) seen rest
       else if has_text n seen then DRepeatedName at :: name_defects (at + 1) seen rest
       else name_defects (at + 1) (n :: seen) rest)

let pattern_defects (p: pattern) : Tot (list defect) = append (pattern_shape p) (name_defects 0 [] p)

let rec refuse_pattern (i: nat) (ds: list defect) : Tot (list refusal) (decreases ds) =
  match ds with
  | [] -> []
  | d :: rest -> FPattern i d :: refuse_pattern i rest

/// A reason is written when it holds a unit above the space.
let rec is_written (s: text) : Tot bool (decreases s) =
  match s with
  | [] -> false
  | c :: rest -> c > 32 || is_written rest

/// The refusals of one row on its own.
let row_refusals (#a: Type0) (allow_raw: bool) (i: nat) (r: row a) : Tot (list refusal) =
  append
    (match matching_of r.kind with
     | ONone -> []
     | OSome m ->
       append (refuse_pattern i (pattern_defects m.path))
         (match m.methods with
          | [] -> [FNoMethod i]
          | _ -> []))
    (append
      (match r.requirement with
       | RPublic reason -> if is_written reason then [] else [FNoReason i]
       | RRequire _ -> [])
      (if is_raw r && not allow_raw then [FRaw i] else []))

let rec each_row (#a: Type0) (allow_raw: bool) (i: nat) (rows: list (row a)) : Tot (list refusal) (decreases rows) =
  match rows with
  | [] -> []
  | r :: rest -> append (row_refusals allow_raw i r) (each_row allow_raw (i + 1) rest)

let rec shared_method (xs: list http_method) (ys: list http_method) : Tot (opt http_method) (decreases xs) =
  match xs with
  | [] -> ONone
  | x :: rest -> if has_method x ys then OSome x else shared_method rest ys

/// A request both rows match, if there is one. A pattern with a shape defect matches nothing, and is refused
/// for the defect.
let row_overlap (#a: Type0) (r1: row a) (r2: row a) : Tot (opt request) =
  match matching_of r1.kind, matching_of r2.kind with
  | OSome m1, OSome m2 ->
    if shape_ok m1.path && shape_ok m2.path then
      (match shared_method m1.methods m2.methods with
       | ONone -> ONone
       | OSome v ->
         (match pattern_overlap (case_rule_of r1.kind) m1.path (case_rule_of r2.kind) m2.path with
          | ONone -> ONone
          | OSome segs -> OSome ({ verb = method_text v; target = path_of segs })))
    else ONone
  | _ -> ONone

let rec overlaps_with (#a: Type0) (i: nat) (r: row a) (j: nat) (rest: list (row a))
  : Tot (list refusal) (decreases rest) =
  match rest with
  | [] -> []
  | r' :: rest' ->
    (match row_overlap r r' with
     | ONone -> overlaps_with i r (j + 1) rest'
     | OSome q -> FOverlap i j q :: overlaps_with i r (j + 1) rest')

let rec overlaps (#a: Type0) (i: nat) (rows: list (row a)) : Tot (list refusal) (decreases rows) =
  match rows with
  | [] -> []
  | r :: rest -> append (overlaps_with i r (i + 1) rest) (overlaps (i + 1) rest)

/// Every fallback after the first; `seen` is the position of the first, once there is one.
let rec second_fallbacks (#a: Type0) (seen: opt nat) (i: nat) (rows: list (row a))
  : Tot (list refusal) (decreases rows) =
  match rows with
  | [] -> []
  | r :: rest ->
    if is_fallback r then
      (match seen with
       | ONone -> second_fallbacks (OSome i) (i + 1) rest
       | OSome f -> FSecondFallback f i :: second_fallbacks seen (i + 1) rest)
    else second_fallbacks seen (i + 1) rest

let rec prefix_defects (at: nat) (p: pattern) : Tot (list prefix_defect) (decreases p) =
  match p with
  | [] -> []
  | SLiteral [] :: rest -> PEmptySegment at :: prefix_defects (at + 1) rest
  | SLiteral t :: rest ->
    if path_units t then prefix_defects (at + 1) rest else PUnit at :: prefix_defects (at + 1) rest
  | _ :: rest -> PNotLiteral at :: prefix_defects (at + 1) rest

let rec refuse_prefix (i: nat) (ds: list prefix_defect) : Tot (list refusal) (decreases ds) =
  match ds with
  | [] -> []
  | d :: rest -> FPrefix i d :: refuse_prefix i rest

let rec each_prefix (i: nat) (ps: list pattern) : Tot (list refusal) (decreases ps) =
  match ps with
  | [] -> []
  | p :: rest ->
    append (refuse_prefix i (match p with | [] -> [PEmpty] | _ -> prefix_defects 0 p)) (each_prefix (i + 1) rest)

let rec same_prefix (p: pattern) (p': pattern) : Tot bool (decreases p) =
  match p, p' with
  | [], [] -> true
  | SLiteral t :: rest, SLiteral t' :: rest' -> same_text IgnoreAsciiCase t t' && same_prefix rest rest'
  | _ -> false

let rec repeats_of (i: nat) (p: pattern) (j: nat) (rest: list pattern) : Tot (list refusal) (decreases rest) =
  match rest with
  | [] -> []
  | p' :: rest' ->
    if same_prefix p p' then FRepeatedPrefix i j :: repeats_of i p (j + 1) rest' else repeats_of i p (j + 1) rest'

let rec repeated_prefixes (i: nat) (ps: list pattern) : Tot (list refusal) (decreases ps) =
  match ps with
  | [] -> []
  | p :: rest -> append (repeats_of i p (i + 1) rest) (repeated_prefixes (i + 1) rest)

/// Every refusal of a surface, in a fixed order, with no early exit. A surface is valid when there is none.
let refusals (#a: Type0) (allow_raw: bool) (s: surface a) : Tot (list refusal) =
  append (each_row allow_raw 0 s.rows)
    (append (overlaps 0 s.rows)
      (append (second_fallbacks ONone 0 s.rows)
        (append (each_prefix 0 s.reserved) (repeated_prefixes 0 s.reserved))))

(* ---- the text form -------------------------------------------------------------------------------- *)

/// Literal text as it is written: a brace is doubled.
let rec escape (s: text) : Tot text (decreases s) =
  match s with
  | [] -> []
  | c :: rest -> if c = 123 || c = 125 then c :: c :: escape rest else c :: escape rest

let capture_text (k: capture) : Tot text =
  match k with
  | CText -> [116; 101; 120; 116]
  | CInteger -> [105; 110; 116; 101; 103; 101; 114]
  | CIdentifier -> [105; 100; 101; 110; 116; 105; 102; 105; 101; 114]

let write_segment (g: segment) : Tot text =
  match g with
  | SLiteral t -> escape t
  | SCapture before n k after ->
    append (escape before) (123 :: append n (58 :: append (capture_text k) (125 :: escape after)))
  | STrailing n -> 123 :: 42 :: append n [125]

let rec write (p: pattern) : Tot text (decreases p) =
  match p with
  | [] -> []
  | g :: rest -> 47 :: append (write_segment g) (write rest)

/// Why a text is not a pattern; each names the position of a segment.
type reading =
  | GNotRooted
  | GBrace : at: nat -> reading
  | GCapture : at: nat -> reading
  | GSecondCapture : at: nat -> reading
  | GTextAroundTrailing : at: nat -> reading
  | GPattern : what: defect -> reading

type read_answer =
  | Read : value: pattern -> read_answer
  | NotRead : why: reading -> read_answer

/// Literal text read as far as it goes: to the end, to a `{` that opens a capture (with what follows it), or
/// to a brace that is neither doubled nor an opening.
type scan =
  | NEnd : lit: text -> scan
  | NOpen : lit: text -> rest: text -> scan
  | NBad

let scan_cons (c: int) (s: scan) : Tot scan =
  match s with
  | NEnd l -> NEnd (c :: l)
  | NOpen l r -> NOpen (c :: l) r
  | NBad -> NBad

let rec scan_literal (s: text) : Tot scan (decreases s) =
  match s with
  | [] -> NEnd []
  | 123 :: 123 :: rest -> scan_cons 123 (scan_literal rest)
  | 123 :: rest -> NOpen [] rest
  | 125 :: 125 :: rest -> scan_cons 125 (scan_literal rest)
  | 125 :: _ -> NBad
  | c :: rest -> scan_cons c (scan_literal rest)

type cut =
  | Cut : left: text -> right: text -> cut
  | NoCut

/// Cut at the first `c`, which goes.
let rec cut_at (c: int) (s: text) : Tot cut (decreases s) =
  match s with
  | [] -> NoCut
  | x :: rest ->
    if x = c then Cut [] rest
    else
      (match cut_at c rest with
       | Cut l r -> Cut (x :: l) r
       | NoCut -> NoCut)

let read_capture (s: text) : Tot (opt capture) =
  if s = capture_text CText then OSome CText
  else if s = capture_text CInteger then OSome CInteger
  else if s = capture_text CIdentifier then OSome CIdentifier
  else ONone

type segment_answer =
  | GRead : value: segment -> segment_answer
  | GNot : why: reading -> segment_answer

/// Read one segment's text: literal text, or literal text around one capture.
let read_segment (at: nat) (s: text) : Tot segment_answer =
  match scan_literal s with
  | NBad -> GNot (GBrace at)
  | NEnd l -> GRead (SLiteral l)
  | NOpen before opened ->
    (match cut_at 125 opened with
     | NoCut -> GNot (GBrace at)
     | Cut body tail ->
       (match scan_literal tail with
        | NBad -> GNot (GBrace at)
        | NOpen _ _ -> GNot (GSecondCapture at)
        | NEnd after ->
          (match body with
           | 42 :: n ->
             (match before, after with
              | [], [] -> GRead (STrailing n)
              | _ -> GNot (GTextAroundTrailing at))
           | _ ->
             (match cut_at 58 body with
              | NoCut -> GNot (GCapture at)
              | Cut n k ->
                (match read_capture k with
                 | ONone -> GNot (GCapture at)
                 | OSome k' -> GRead (SCapture before n k' after))))))

let rec read_segments (at: nat) (ss: list text) : Tot read_answer (decreases ss) =
  match ss with
  | [] -> Read []
  | s :: rest ->
    (match read_segment at s with
     | GNot why -> NotRead why
     | GRead g ->
       (match read_segments (at + 1) rest with
        | NotRead why -> NotRead why
        | Read gs -> Read (g :: gs)))

/// The pattern reader: the text form's pattern, or the first reason there is none.
let read (s: text) : Tot read_answer =
  match s with
  | 47 :: rest ->
    (match read_segments 0 (split rest) with
     | NotRead why -> NotRead why
     | Read p ->
       (match pattern_defects p with
        | [] -> Read p
        | d :: _ -> NotRead (GPattern d)))
  | _ -> NotRead GNotRooted
