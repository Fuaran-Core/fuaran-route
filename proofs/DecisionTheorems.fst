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

/// What is proved about `DecisionModel`, and about what a capture reads. Checked, never extracted.
///
///   1. `captured_spec`: a capture's value is what lies between its texts, and its type reads every unit of it.
///   2. `head_matched`: what a request that the head step matched has passed.
///   3. `hidden_is_missing`: a row this build does not have and a row nobody wrote answer alike.
///   4. `serves_exactly`: when a request is served, and when it waits for approval, exactly.
///   5. `not_good_is_nobody_or_refused`: what follows when what a request presented is not good.
///   6. `narrowing_never_widens`: the scope carried is the one narrowed, asked about and within the grant.
///   7. `head_decides_first`: what the head step answers, no stage changes.
///   8. `stages_in_order`: the calls made are a first part of the stages due, in the fixed order.
module DecisionTheorems

open RouteModel
open RouteTheorems
open DecisionModel

#set-options "--fuel 1 --ifuel 1"

(* ---- what a capture reads -------------------------------------------------------------------------- *)

let rec take_and_drop (n: int) (s: text)
  : Lemma (ensures append (take n s) (drop n s) == s) (decreases s) =
  match s with
  | [] -> ()
  | _ :: rest -> if n <= 0 then () else take_and_drop (n - 1) rest

let rec drop_twice (a b: nat) (s: text)
  : Lemma (ensures drop a (drop b s) == drop (a + b) s) (decreases s) =
  match s with
  | [] -> ()
  | _ :: rest -> if b = 0 then () else drop_twice a (b - 1) rest

/// **A capture's value.** For a segment the capture matches: the segment is a text equal to the text before under
/// the case rule, then the value, then a text equal to the text after; the value has at least one unit; and every
/// unit of it is one the capture's type reads. So an integer capture holds digits and nothing else.
let captured_spec (r: case_rule) (before n: text) (k: capture) (after s: text)
  : Lemma (requires segment_matches r (SCapture before n k after) s)
    (ensures
      (let v = between before after s in
        let front = take (len before) s in
        let back = drop (len s - len after) s in
        s == append front (append v back) /\ same_text r before front /\ same_text r after back /\ len v >= 1 /\
        (forall (i: nat). {:pattern (at v i)} i < len v ==> reads_unit k (at v i)))) =
  capture_spec r before n k after s;
  let v = between before after s in
  let middle = drop (len before) s in
  let front = take (len before) s in
  let back = drop (len s - len after) s in
  take_and_drop (len before) s;
  take_and_drop (len s - len before - len after) middle;
  drop_twice (len s - len before - len after) (len before) s;
  introduce forall (i: nat). i < len before ==> same_unit r (at before i) (at front (0 + i))
  with (if i < len before then assert (same_unit r (at before i) (at s (0 + i))) else ());
  same_text_spec r before front;
  introduce forall (i: nat). i < len after ==> same_unit r (at after i) (at back (0 + i))
  with (if i < len after then assert (same_unit r (at after i) (at s ((len s - len after) + i))) else ());
  same_text_spec r after back;
  introduce forall (i: nat). i < len v ==> reads_unit k (at v i)
  with (if i < len v then assert (reads_unit k (at s (i + len before))) else ())

(* ---- the rows of this build ------------------------------------------------------------------------ *)

let rec existing_here (#a: Type0) (d: bool) (rows: list (row a)) (i: nat) (r: row a)
  : Lemma (requires nth (existing_rows d rows) i == OSome r)
    (ensures (r.development_only ==> d) /\ (exists (j: nat). nth rows j == OSome r)) (decreases rows) =
  match rows with
  | [] -> ()
  | x :: rest ->
    if x.development_only && not d then begin
      existing_here d rest i r;
      eliminate exists (j: nat). nth rest j == OSome r
      with (assert (nth rows (j + 1) == OSome r))
    end
    else if i = 0 then assert (nth rows 0 == OSome r)
    else begin
      existing_here d rest (i - 1) r;
      eliminate exists (j: nat). nth rest j == OSome r
      with (assert (nth rows (j + 1) == OSome r))
    end

let rec existing_no_more (#a: Type0) (p: (row a -> Tot bool)) (d: bool) (rows: list (row a))
  : Lemma (ensures count p (existing_rows d rows) <= count p rows) (decreases rows) =
  match rows with
  | [] -> ()
  | _ :: rest -> existing_no_more p d rest

let rec existing_twice (#a: Type0) (d: bool) (rows: list (row a))
  : Lemma (ensures existing_rows d (existing_rows d rows) == existing_rows d rows) (decreases rows) =
  match rows with
  | [] -> ()
  | _ :: rest -> existing_twice d rest

/// The request a match reads, of a request the head step reads.
let read_as (q: head_request) : Tot request = { verb = q.verb_text; target = path_part q.raw_target }

/// **What a matched request has passed.** No rule on the target refuses it; it names one host, a declared one; the row
/// is the one `find` answers over the rows this build has, and is a row of the surface; a row of a development
/// build was matched in one; and the row's own rules refuse nothing. In a valid surface no second row matches.
let head_matched (#a: Type0) (raw: bool) (rules: head_rules) (s: surface a) (q: head_request)
  : Lemma
    (match head rules s q with
     | HRefused _ -> True
     | HMatched m ->
       m.asked == q /\ read_method q.verb_text == OSome m.verb_read /\ target_refusal q.raw_target == ONone /\
       host_ok rules q /\ find (existing rules s) (read_as q) == OSome m.found /\
       (exists (i: nat). nth s.rows i == OSome m.found) /\ (m.found.development_only ==> rules.development) /\
       row_refusal rules q m.found == ONone /\
       (refusals raw s == [] ==> count (row_matches (read_as q)) (existing rules s).rows <= 1)) =
  match head rules s q with
  | HRefused _ -> ()
  | HMatched m ->
    fallback_answers_last (existing rules s) (read_as q);
    eliminate exists (i: nat). nth (existing rules s).rows i == OSome m.found
    with (existing_here rules.development s.rows i m.found);
    introduce refusals raw s == [] ==> count (row_matches (read_as q)) (existing rules s).rows <= 1
    with begin
      at_most_one raw s (read_as q);
      existing_no_more (row_matches (read_as q)) rules.development s.rows
    end

/// **A hidden row is a missing one.** The head step answers over a surface as it does over the same surface without
/// the rows this build does not have: the same row, or the same reason and the same thing told.
let hidden_is_missing (#a: Type0) (rules: head_rules) (s: surface a) (q: head_request)
  : Lemma (head rules s q == head rules (existing rules s) q) = existing_twice rules.development s.rows

(* ---- when a request is served ---------------------------------------------------------------------- *)

/// The stages before the admit stage let the request through, and it is from `c`: the identify stage answered, the
/// cross-site check passed where the row's class calls for it, and the scope is the one narrowed for this row. Where
/// what was presented is not good, only a public row lets the request through, and it is from nobody.
let reached (#a #p #s: Type0) (st: stages a p s) (m: matched a) (c: caller p s) : Tot prop =
  (checks_cross_site (class_of m.found.kind) m.verb_read ==> st.is_cross_site m.asked = false) /\
  (match st.identify m.asked, c with
   | IIdentified who, Known who' scope -> who' == who /\ scope == st.narrow who m.found
   | IAnonymous, Nobody -> True
   | IRefused, Nobody -> RPublic? m.found.requirement
   | _ -> False)

/// The flood stage let it through, where the row has a limit.
let not_flooded (#a #p #s: Type0) (st: stages a p s) (m: matched a) (c: caller p s) : Tot prop =
  match m.found.flood with
  | ONone -> True
  | OSome limit -> st.within_flood m.asked c m.found limit = true

/// The row asks for nothing, or the admit stage admitted this principal, with this scope, for this requirement.
let met (#a #p #s: Type0) (st: stages a p s) (m: matched a) (c: caller p s) : Tot prop =
  match m.found.requirement, c with
  | RPublic _, _ -> True
  | RRequire what, Known who scope -> st.admit who scope what == AAdmitted
  | RRequire _, Nobody -> False

#push-options "--fuel 2 --ifuel 2"
/// **Nothing is served without admission.** For every surface, rules, request and stages: a request is served with a
/// value exactly when the head step matched the row the value is about, the caller the value names is the one the
/// identify and narrow stages gave, the cross-site check passed where it is called for, the row is public or the
/// admit stage admitted that caller for that row's requirement, and the flood stage passed where there is a limit.
let serves_exactly
  (#a #p #s: Type0) (rules: head_rules) (sf: surface a) (st: stages a p s) (q: head_request)
  (v: admission_value a p s)
  : Lemma
    ((decide rules sf st q).verdict == VServe v <==>
      (head rules sf q == HMatched v.about /\ reached st v.about v.from /\ met st v.about v.from /\
        not_flooded st v.about v.from)) = ()

/// **A request waits for approval exactly when** the head step matched it, the row has a requirement, the stages let
/// it through, and the admit stage answered that approval is needed.
let waits_exactly
  (#a #p #s: Type0) (rules: head_rules) (sf: surface a) (st: stages a p s) (q: head_request)
  (w: approval a p s)
  : Lemma
    ((decide rules sf st q).verdict == VNeedsApproval w <==>
      (head rules sf q == HMatched w.for_match /\ w.for_match.found.requirement == RRequire w.what /\
        reached st w.for_match (Known w.asker w.under_scope) /\
        st.admit w.asker w.under_scope w.what == ANeedsApproval /\
        not_flooded st w.for_match (Known w.asker w.under_scope))) = ()

/// A caller nobody identified is served on a public row alone, and is never put up for approval.
let nobody_is_served_publicly
  (#a #p #s: Type0) (rules: head_rules) (sf: surface a) (st: stages a p s) (q: head_request)
  : Lemma (requires ~(IIdentified? (st.identify q)))
    (ensures (match (decide rules sf st q).verdict with
      | VServe v -> v.from == Nobody /\ RPublic? v.about.found.requirement
      | VNeedsApproval _ -> False
      | VRefused _ -> True)) = ()

/// The same stages, where identify answers that nobody is there.
let with_nobody (#a #p #s: Type0) (st: stages a p s) : Tot (stages a p s) =
  { st with identify = (fun _ -> IAnonymous) }

/// **What is not good is nobody's on a public row, and is refused on any other.** Where the identify stage answers
/// that what was presented is not good: on a row that needs somebody the request is refused for that reason and no
/// other stage is called, so it is never served there; on a public row the decision, the calls included, is the one
/// made where nobody is there.
let not_good_is_nobody_or_refused
  (#a #p #s: Type0) (rules: head_rules) (sf: surface a) (st: stages a p s) (q: head_request)
  : Lemma (requires IRefused? (st.identify q))
    (ensures (match head rules sf q with
      | HRefused _ -> True
      | HMatched m ->
        let o = decide rules sf st q in
        if RPublic? m.found.requirement then o == decide rules sf (with_nobody st) q
        else o == { verdict = VRefused (refuse_by m.found WCredential); calls = [CIdentify] })) = ()

(* ---- narrowing ------------------------------------------------------------------------------------- *)

/// Every time the admit stage was asked, it was about this principal, this scope and this requirement.
let rec asked_only_about (#a #p #s: Type0) (who: p) (scope: s) (what: a) (cs: list (call a p s))
  : Tot prop (decreases cs) =
  match cs with
  | [] -> True
  | CAdmit who' scope' what' :: rest ->
    who' == who /\ scope' == scope /\ what' == what /\ asked_only_about who scope what rest
  | _ :: rest -> asked_only_about who scope what rest

let rec asked_to_admit (#a #p #s: Type0) (cs: list (call a p s)) : Tot bool (decreases cs) =
  match cs with
  | [] -> false
  | CAdmit _ _ _ :: _ -> true
  | _ :: rest -> asked_to_admit rest

let rec asked_to_narrow (#a #p #s: Type0) (cs: list (call a p s)) : Tot bool (decreases cs) =
  match cs with
  | [] -> false
  | CNarrow _ :: _ -> true
  | _ :: rest -> asked_to_narrow rest

/// The scope a request goes on with, after the decision: the narrowed one, within the grant, and the only one the
/// admit stage was asked about.
let carried
  (#a #p #s: Type0) (within: (s -> s -> Tot prop)) (grant: (p -> Tot s)) (st: stages a p s) (m: matched a)
  (who: p) (scope: s) (cs: list (call a p s))
  : Tot prop =
  st.identify m.asked == IIdentified who /\ scope == st.narrow who m.found /\ within scope (grant who) /\
  (match m.found.requirement with
   | RPublic _ -> asked_to_admit cs = false
   | RRequire what -> asked_to_admit cs = true /\ asked_only_about who scope what cs)
#pop-options

#push-options "--fuel 6 --ifuel 2"
/// **Narrowing never widens.** Where the narrow stage keeps its contract, that the scope it answers for a principal
/// and a row is within that principal's grant, the scope a request is served with, or put up for approval with, is
/// within the grant of the principal identified; it is the scope the narrow stage answered for that principal and the
/// matched row; and it is the one scope the admit stage was asked about. A caller nobody identified carries no
/// scope, and the narrow stage was not asked for one. `within` is any relation, and `grant` any function.
let narrowing_never_widens
  (#a #p #s: Type0) (within: (s -> s -> Tot prop)) (grant: (p -> Tot s))
  (rules: head_rules) (sf: surface a) (st: stages a p s) (q: head_request)
  : Lemma
    (requires (forall (who: p) (r: row a). within (st.narrow who r) (grant who)))
    (ensures
      (let o = decide rules sf st q in
        match o.verdict with
        | VServe v ->
          (match v.from with
           | Known who scope -> carried within grant st v.about who scope o.calls
           | Nobody -> asked_to_narrow o.calls = false)
        | VNeedsApproval w -> carried within grant st w.for_match w.asker w.under_scope o.calls
        | VRefused _ -> True)) = ()
#pop-options

(* ---- the head step comes first --------------------------------------------------------------------- *)

/// The match a verdict is about, where it is about one.
let about_match (#a #p #s: Type0) (v: verdict a p s) : Tot (opt (matched a)) =
  match v with
  | VServe v -> OSome v.about
  | VNeedsApproval w -> OSome w.for_match
  | VRefused _ -> ONone

#push-options "--fuel 2 --ifuel 2"
/// **No stage changes what the head step answers.** Where the head step refuses, the decision is that refusal and no
/// stage was called, whatever the stages are. Where it matches a row, a value served or put up for approval is about
/// that match, whatever the stages are. This would be false of a decision that asked who was calling before it read
/// the target, or that let a stage choose the row.
let head_decides_first
  (#a #p #s: Type0) (rules: head_rules) (sf: surface a) (st: stages a p s) (q: head_request)
  : Lemma
    (let o = decide rules sf st q in
      match head rules sf q with
      | HRefused why -> o.verdict == VRefused why /\ o.calls == []
      | HMatched m -> Cons? o.calls /\ (about_match o.verdict == ONone \/ about_match o.verdict == OSome m)) = ()
#pop-options

(* ---- the order of the stages ----------------------------------------------------------------------- *)

type stage =
  | SIdentify
  | SCrossSite
  | SNarrow
  | SAdmit
  | SFlood

let stage_of (#a #p #s: Type0) (c: call a p s) : Tot stage =
  match c with
  | CIdentify -> SIdentify
  | CCrossSite -> SCrossSite
  | CNarrow _ -> SNarrow
  | CAdmit _ _ _ -> SAdmit
  | CFlood _ _ -> SFlood

let rec stages_of (#a #p #s: Type0) (cs: list (call a p s)) : Tot (list stage) (decreases cs) =
  match cs with
  | [] -> []
  | c :: rest -> stage_of c :: stages_of rest

/// The stages due for a matched request, in the fixed order. The check, the narrowing, the admission and the flood
/// limit are due where the row and the caller call for them.
let due (#a: Type0) (m: matched a) (identified: bool) : Tot (list stage) =
  append [SIdentify]
    (append (if checks_cross_site (class_of m.found.kind) m.verb_read then [SCrossSite] else [])
      (append (if identified then [SNarrow] else [])
        (append (if RRequire? m.found.requirement then [SAdmit] else [])
          (if OSome? m.found.flood then [SFlood] else []))))

let rec first_part (xs ys: list stage) : Tot bool (decreases xs) =
  match xs, ys with
  | [], _ -> true
  | x :: xs', y :: ys' -> x = y && first_part xs' ys'
  | _ -> false

#push-options "--fuel 7 --ifuel 2"
/// **The order of the stages.** The stages called are a first part of the stages due: none is skipped, repeated or
/// called out of its place, and none is called after a refusal. Where the request is served or waits for approval, all
/// of them were called.
let stages_in_order (#a #p #s: Type0) (st: stages a p s) (m: matched a)
  : Lemma
    (let o = admission st m in
      let all = due m (IIdentified? (st.identify m.asked)) in
      first_part (stages_of o.calls) all /\ (VRefused? o.verdict \/ stages_of o.calls == all)) = ()
#pop-options
