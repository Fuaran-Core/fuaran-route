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

/// The model of the request decision: the head step, which reads the request alone, and the admission step, which
/// asks the host's stages in a fixed order. Definitions only; what is proved about them is in
/// `DecisionTheorems.fst`.
///
/// A stage is a pure function here. The library's are asynchronous and may read a store, but each is called at most
/// once for a request, so whatever a host answers is the answer of some function. The admission step also returns
/// the calls it made, with their arguments, which is what lets a theorem speak of the order.
module DecisionModel

open RouteModel

#set-options "--fuel 1 --ifuel 1"

(* ---- the request and what the head step is told --------------------------------------------------- *)

type header = {
  field: text;
  content: text;
}

/// A request before its body: the target is as the server received it. `unannounced` says that a body follows
/// which no header announces.
type head_request = {
  verb_text: text;
  raw_target: text;
  headers: list header;
  unannounced: bool;
}

type header_limit = {
  most_fields: int;
  most_units: int;
}

type head_rules = {
  hosts: list text;
  api: header_limit;
  page: header_limit;
  asset: header_limit;
  inbound: header_limit;
  development: bool;
}

(* ---- why a request is refused, and what the client is told ----------------------------------------- *)

type reason =
  | WNotOriginForm
  | WEncodedSlash
  | WDotSegment
  | WBackslash
  | WNul
  | WOverlong
  | WMalformed
  | WHost
  | WNoRow
  | WMethod
  | WBody
  | WManyHeaders
  | WLargeHeader
  | WCredential
  | WNotIdentified
  | WCrossSite
  | WNotAdmitted
  | WFlood

type told =
  | TBadRequest
  | TNotFound
  | TMethodNotAllowed : allowed: list http_method -> told
  | TBodyTooLarge
  | THeadersTooLarge
  | TSignIn
  | TForbidden
  | TTooManyRequests

type refused = {
  reason: reason;
  told: told;
}

/// What a reason tells the client, for a row that hides nothing. `allowed` is the methods the path may be said to
/// answer, and is read for `WMethod` alone.
let tells (allowed: list http_method) (w: reason) : Tot told =
  match w with
  | WNoRow -> TNotFound
  | WMethod -> if Cons? allowed then TMethodNotAllowed allowed else TNotFound
  | WBody -> TBodyTooLarge
  | WManyHeaders -> THeadersTooLarge
  | WLargeHeader -> THeadersTooLarge
  | WCredential -> TSignIn
  | WNotIdentified -> TSignIn
  | WCrossSite -> TForbidden
  | WNotAdmitted -> TForbidden
  | WFlood -> TTooManyRequests
  | _ -> TBadRequest

let refuse (w: reason) : Tot refused = { reason = w; told = tells [] w }

/// A refusal by a row. A row of a development build tells the client that nothing is there.
let refuse_by (#a: Type0) (r: row a) (w: reason) : Tot refused =
  if r.development_only then { reason = w; told = TNotFound } else refuse w

(* ---- the target ------------------------------------------------------------------------------------ *)

let hex_value (c: int) : Tot (opt int) =
  if is_digit c then OSome (c - 48)
  else if c >= 65 && c <= 70 then OSome (c - 55)
  else if c >= 97 && c <= 102 then OSome (c - 87)
  else ONone

/// The byte a text begins with, percent-encoded.
let encoded (s: text) : Tot (opt int) =
  match s with
  | 37 :: h :: l :: _ ->
    (match hex_value h, hex_value l with
     | OSome h', OSome l' -> OSome (16 * h' + l')
     | _ -> ONone)
  | _ -> ONone

let rec holds_encoded (b: int) (s: text) : Tot bool (decreases s) =
  match s with
  | [] -> false
  | _ :: rest -> encoded s = OSome b || holds_encoded b rest

let rec holds_unit (c: int) (s: text) : Tot bool (decreases s) =
  match s with
  | [] -> false
  | x :: rest -> x = c || holds_unit c rest

/// Whether two bytes begin a UTF-8 sequence longer than its character needs. The five- and six-byte forms are the
/// ones an older definition had.
let overlong (b: int) (next: int) : Tot bool =
  next >= 128 &&
  (((b = 192 || b = 193) && next <= 191)
   || (b = 224 && next <= 159)
   || (b = 240 && next <= 143)
   || (b = 248 && next <= 135)
   || (b = 252 && next <= 131))

let rec holds_overlong (s: text) : Tot bool (decreases s) =
  match s with
  | [] -> false
  | _ :: rest ->
    (match encoded s, encoded (drop 3 s) with
     | OSome b, OSome next -> overlong b next
     | _ -> false)
    || holds_overlong rest

/// A `%` that two hexadecimal digits do not follow.
let rec holds_malformed (s: text) : Tot bool (decreases s) =
  match s with
  | [] -> false
  | c :: rest -> (c = 37 && ONone? (encoded s)) || holds_malformed rest

/// Take one dot from the front of a segment, written `.` or percent-encoded.
let past_dot (s: text) : Tot (opt text) =
  match s with
  | 46 :: rest -> OSome rest
  | _ -> if encoded s = OSome 46 then OSome (drop 3 s) else ONone

/// `.` or `..`, each dot in either spelling.
let is_dot_segment (s: text) : Tot bool =
  match past_dot s with
  | OSome [] -> true
  | OSome rest -> past_dot rest = OSome []
  | ONone -> false

let rec any_dot_segment (segs: list text) : Tot bool (decreases segs) =
  match segs with
  | [] -> false
  | s :: rest -> is_dot_segment s || any_dot_segment rest

/// The target up to its query.
let rec path_part (t: text) : Tot text (decreases t) =
  match t with
  | [] -> []
  | c :: rest -> if c = 63 then [] else c :: path_part rest

let origin_form (t: text) : Tot bool =
  match t with
  | 47 :: _ -> true
  | _ -> false

/// Why a target is refused before anything is matched, or nothing. The rules about how a path divides read the path;
/// the rules about what its characters are read the whole target, the query included.
let target_refusal (t: text) : Tot (opt reason) =
  let p = path_part t in
  if not (origin_form t) then OSome WNotOriginForm
  else if holds_encoded 47 p then OSome WEncodedSlash
  else if any_dot_segment (split p) then OSome WDotSegment
  else if holds_unit 92 p || holds_encoded 92 p then OSome WBackslash
  else if holds_unit 0 t || holds_encoded 0 t then OSome WNul
  else if holds_overlong t then OSome WOverlong
  else if holds_malformed p then OSome WMalformed
  else ONone

(* ---- the host, the headers and the body ------------------------------------------------------------ *)

let host_field : text = [104; 111; 115; 116]

let length_field : text = [99; 111; 110; 116; 101; 110; 116; 45; 108; 101; 110; 103; 116; 104]

let transfer_field : text =
  [116; 114; 97; 110; 115; 102; 101; 114; 45; 101; 110; 99; 111; 100; 105; 110; 103]

/// The contents of every header of this name, in order. A name compares under ASCII folding.
let rec contents (name: text) (hs: list header) : Tot (list text) (decreases hs) =
  match hs with
  | [] -> []
  | h :: rest -> if same_text IgnoreAsciiCase name h.field then h.content :: contents name rest else contents name rest

let rec declared (hosts: list text) (h: text) : Tot bool (decreases hosts) =
  match hosts with
  | [] -> false
  | x :: rest -> same_text IgnoreAsciiCase x h || declared rest h

/// Exactly one host, not empty, and on the list. An empty list declares none.
let host_ok (rules: head_rules) (q: head_request) : Tot bool =
  match contents host_field q.headers with
  | [h] -> Cons? h && declared rules.hosts h
  | _ -> false

let rec all_zeros (s: text) : Tot bool (decreases s) =
  match s with
  | [] -> true
  | c :: rest -> c = 48 && all_zeros rest

/// Every content length is written as zero.
let rec no_length (values: list text) : Tot bool (decreases values) =
  match values with
  | [] -> true
  | v :: rest -> Cons? v && all_zeros v && no_length rest

let has_body (q: head_request) : Tot bool =
  q.unannounced || Cons? (contents transfer_field q.headers) || not (no_length (contents length_field q.headers))

let header_limit_of (rules: head_rules) (l: route_class) : Tot header_limit =
  match l with
  | LApi -> rules.api
  | LPage -> rules.page
  | LAsset -> rules.asset
  | LInbound -> rules.inbound

let rec any_larger (most: int) (hs: list header) : Tot bool (decreases hs) =
  match hs with
  | [] -> false
  | h :: rest -> len h.field + len h.content > most || any_larger most rest

(* ---- the match ------------------------------------------------------------------------------------- *)

let rec existing_rows (#a: Type0) (development: bool) (rows: list (row a)) : Tot (list (row a)) (decreases rows) =
  match rows with
  | [] -> []
  | r :: rest ->
    if r.development_only && not development then existing_rows development rest
    else r :: existing_rows development rest

/// The surface as this build has it: a row of a development build is not there in any other.
let existing (#a: Type0) (rules: head_rules) (s: surface a) : Tot (surface a) =
  { rows = existing_rows rules.development s.rows; reserved = s.reserved }

#push-options "--fuel 4 --ifuel 2"
/// A text with every percent-encoded ASCII character written plainly.
let rec plain (s: text) : Tot text (decreases (len s)) =
  match s with
  | [] -> []
  | c :: rest ->
    (match encoded s, rest with
     | OSome b, _ :: _ :: rest' -> if b < 128 then b :: plain rest' else c :: plain rest
     | _ -> c :: plain rest)
#pop-options

let rec plain_all (segs: list text) : Tot (list text) (decreases segs) =
  match segs with
  | [] -> []
  | s :: rest -> plain s :: plain_all rest

let rec plain_prefix (p: pattern) : Tot pattern (decreases p) =
  match p with
  | [] -> []
  | SLiteral t :: rest -> SLiteral (plain t) :: plain_prefix rest
  | g :: rest -> g :: plain_prefix rest

let rec plain_prefixes (ps: list pattern) : Tot (list pattern) (decreases ps) =
  match ps with
  | [] -> []
  | p :: rest -> plain_prefix p :: plain_prefixes rest

/// Whether a path is under a reserved prefix once both are written plainly.
let reserved_plainly (reserved: list pattern) (path: text) : Tot bool =
  match path_segments path with
  | OSome segs -> under_any (plain_prefixes reserved) (plain_all segs)
  | ONone -> false

/// The answer the head step takes: the fallback does not answer for a reserved prefix written in another spelling.
let head_answer (#a: Type0) (s: surface a) (verb: text) (path: text) : Tot (opt (answered a)) =
  match answer s ({ verb = verb; target = path }) with
  | ONone -> ONone
  | OSome found ->
    if is_fallback found.answering && reserved_plainly s.reserved path then ONone else OSome found

let every_method : list http_method = [MGet; MHead; MPost; MPut; MPatch; MDelete; MOptions]

/// The rows that answer a path, one for each method some row answers there.
let rec answering_at (#a: Type0) (s: surface a) (path: text) (ms: list http_method)
  : Tot (list (row a)) (decreases ms) =
  match ms with
  | [] -> []
  | m :: rest ->
    (match head_answer s (method_text m) path with
     | OSome found -> found.answering :: answering_at s path rest
     | ONone -> answering_at s path rest)

/// The methods some row answers at a path, the rows of a development build left out.
let rec shown_at (#a: Type0) (s: surface a) (path: text) (ms: list http_method)
  : Tot (list http_method) (decreases ms) =
  match ms with
  | [] -> []
  | m :: rest ->
    (match head_answer s (method_text m) path with
     | OSome found ->
       if found.answering.development_only then shown_at s path rest else m :: shown_at s path rest
     | ONone -> shown_at s path rest)

/// Why no row answered: nothing answers the path, or a row does under another method.
let refuse_unmatched (#a: Type0) (s: surface a) (path: text) : Tot refused =
  match answering_at s path every_method with
  | [] -> refuse WNoRow
  | _ -> { reason = WMethod; told = tells (shown_at s path every_method) WMethod }

(* ---- the head step --------------------------------------------------------------------------------- *)

/// A request the head step matched to a row.
type matched (a: Type0) = {
  asked: head_request;
  verb_read: http_method;
  found: row a;
  read_by: list captured;
}

type head_step (a: Type0) =
  | HMatched : m: matched a -> head_step a
  | HRefused : why: refused -> head_step a

/// The rules a row brings: whether it takes a body, and how many headers its class allows, of what size.
let row_refusal (#a: Type0) (rules: head_rules) (q: head_request) (r: row a) : Tot (opt reason) =
  let limit = header_limit_of rules (class_of r.kind) in
  if r.body_bytes = 0 && has_body q then OSome WBody
  else if len q.headers > limit.most_fields then OSome WManyHeaders
  else if any_larger limit.most_units q.headers then OSome WLargeHeader
  else ONone

/// The head step: a row with what its captures read, or why not. It reads the request and nothing else.
let head (#a: Type0) (rules: head_rules) (s: surface a) (q: head_request) : Tot (head_step a) =
  match target_refusal q.raw_target with
  | OSome w -> HRefused (refuse w)
  | ONone ->
    if not (host_ok rules q) then HRefused (refuse WHost)
    else
      let path = path_part q.raw_target in
      let s' = existing rules s in
      (match read_method q.verb_text, head_answer s' q.verb_text path with
       | OSome v, OSome found ->
         (match row_refusal rules q found.answering with
          | OSome w -> HRefused (refuse_by found.answering w)
          | ONone ->
            HMatched ({ asked = q; verb_read = v; found = found.answering; read_by = found.read_from }))
       | _ -> HRefused (refuse_unmatched s' path))

(* ---- the stages ------------------------------------------------------------------------------------ *)

/// What the identify stage answers: a principal, nobody, or that what was presented is not good.
type identity (p: Type0) =
  | IIdentified : who: p -> identity p
  | IAnonymous
  | IRefused

type admittance =
  | AAdmitted
  | ANeedsApproval
  | ARefused

/// Who a request is from: nobody, who has no scope, or a principal with the scope narrowed for the row.
type caller (p: Type0) (s: Type0) =
  | Nobody
  | Known : who: p -> scope: s -> caller p s

/// What the host supplies. It cannot say when a stage is asked.
noeq
type stages (a: Type0) (p: Type0) (s: Type0) = {
  identify: (head_request -> Tot (identity p));
  is_cross_site: (head_request -> Tot bool);
  narrow: (p -> row a -> Tot s);
  admit: (p -> s -> a -> Tot admittance);
  within_flood: (head_request -> caller p s -> row a -> flood_limit -> Tot bool);
}

/// Whether a class calls for the cross-site check on a method.
let checks_cross_site (l: route_class) (m: http_method) : Tot bool =
  match l, m with
  | LInbound, _ -> false
  | _, MOptions -> false
  | LApi, _ -> true
  | _, MGet -> false
  | _, MHead -> false
  | _ -> true

type admission_value (a: Type0) (p: Type0) (s: Type0) = {
  from: caller p s;
  about: matched a;
}

type approval (a: Type0) (p: Type0) (s: Type0) = {
  asker: p;
  under_scope: s;
  what: a;
  for_match: matched a;
}

type verdict (a: Type0) (p: Type0) (s: Type0) =
  | VServe : value: admission_value a p s -> verdict a p s
  | VNeedsApproval : wanted: approval a p s -> verdict a p s
  | VRefused : why: refused -> verdict a p s

/// One call of a stage, with what it was asked about.
type call (a: Type0) (p: Type0) (s: Type0) =
  | CIdentify
  | CCrossSite
  | CNarrow : who: p -> call a p s
  | CAdmit : who: p -> scope: s -> what: a -> call a p s
  | CFlood : from: caller p s -> limit: flood_limit -> call a p s

type outcome (a: Type0) (p: Type0) (s: Type0) = {
  verdict: verdict a p s;
  calls: list (call a p s);
}

(* ---- the admission step ---------------------------------------------------------------------------- *)

let decided (#a #p #s: Type0) (v: verdict a p s) : Tot (outcome a p s) = { verdict = v; calls = [] }

let after (#a #p #s: Type0) (c: call a p s) (o: outcome a p s) : Tot (outcome a p s) =
  { verdict = o.verdict; calls = c :: o.calls }

/// The flood limit, where the row has one; then the verdict that was waiting for it.
let flood_stage (#a #p #s: Type0) (st: stages a p s) (m: matched a) (from: caller p s) (waiting: verdict a p s)
  : Tot (outcome a p s) =
  match m.found.flood with
  | ONone -> decided waiting
  | OSome limit ->
    after (CFlood from limit)
      (if st.within_flood m.asked from m.found limit then decided waiting
       else decided (VRefused (refuse_by m.found WFlood)))

/// The row's requirement: a public row has none to ask about, and nobody meets any other.
let admit_stage (#a #p #s: Type0) (st: stages a p s) (m: matched a) (from: caller p s) : Tot (outcome a p s) =
  let serve = VServe ({ from = from; about = m }) in
  match m.found.requirement, from with
  | RPublic _, _ -> flood_stage st m from serve
  | RRequire _, Nobody -> decided (VRefused (refuse_by m.found WNotIdentified))
  | RRequire what, Known who scope ->
    after (CAdmit who scope what)
      (match st.admit who scope what with
       | AAdmitted -> flood_stage st m from serve
       | ANeedsApproval ->
         flood_stage st m from (VNeedsApproval ({ asker = who; under_scope = scope; what = what; for_match = m }))
       | ARefused -> decided (VRefused (refuse_by m.found WNotAdmitted)))

/// Narrowing, where there is a principal to narrow.
let narrow_stage (#a #p #s: Type0) (st: stages a p s) (m: matched a) (who: opt p) : Tot (outcome a p s) =
  match who with
  | ONone -> admit_stage st m Nobody
  | OSome w -> after (CNarrow w) (admit_stage st m (Known w (st.narrow w m.found)))

/// The cross-site check, where the row's class calls for it.
let cross_site_stage (#a #p #s: Type0) (st: stages a p s) (m: matched a) (who: opt p) : Tot (outcome a p s) =
  if checks_cross_site (class_of m.found.kind) m.verb_read then
    after CCrossSite
      (if st.is_cross_site m.asked then decided (VRefused (refuse_by m.found WCrossSite)) else narrow_stage st m who)
  else narrow_stage st m who

/// The admission step: identify, the cross-site check, narrow, admit, the flood limit. What is not good is refused by
/// a row that needs somebody, and is nobody's on a public row.
let admission (#a #p #s: Type0) (st: stages a p s) (m: matched a) : Tot (outcome a p s) =
  after CIdentify
    (match st.identify m.asked, m.found.requirement with
     | IIdentified who, _ -> cross_site_stage st m (OSome who)
     | IRefused, RRequire _ -> decided (VRefused (refuse_by m.found WCredential))
     | IRefused, RPublic _ -> cross_site_stage st m ONone
     | IAnonymous, _ -> cross_site_stage st m ONone)

/// The decision: the head step, and the admission step over what it matched.
let decide (#a #p #s: Type0) (rules: head_rules) (sf: surface a) (st: stages a p s) (q: head_request)
  : Tot (outcome a p s) =
  match head rules sf q with
  | HRefused why -> decided (VRefused why)
  | HMatched m -> admission st m
