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

/// What is proved about `BodyModel`. Checked, never extracted.
///
///   1. `body_within_limit`: what is handed on is never more than the limit, whatever is done and in whatever order.
///   2. `handed_in_order`: it is the first pieces that came, each whole, unchanged and once.
///   3. `whole_body_handed_on`: a body within the limit is handed on whole, and then its end is.
///   4. `refused_exactly`: a body that is read out is refused exactly where more than the limit came.
///   5. `closed_for_good`: after a refusal or an answer nothing more is handed on, and nothing more is refused.
module BodyTheorems

open RouteModel
open BodyModel

#set-options "--fuel 1 --ifuel 1"

(* ---- what a list of acts hands on ------------------------------------------------------------------- *)

let rec sum (#b: Type0) (ps: list (piece b)) : Tot nat (decreases ps) =
  match ps with
  | [] -> 0
  | p :: rest -> p.size + sum rest

/// The pieces that were handed on.
let rec handed (#b: Type0) (ss: list (said b)) : Tot (list (piece b)) (decreases ss) =
  match ss with
  | [] -> []
  | SPiece p :: rest -> p :: handed rest
  | _ :: rest -> handed rest

/// Whether a read was told that the body went past the limit.
let rec refused (#b: Type0) (ss: list (said b)) : Tot bool (decreases ss) =
  match ss with
  | [] -> false
  | SPastLimit :: _ -> true
  | _ :: rest -> refused rest

/// The pieces the server had for the reads.
let rec arrived (#b: Type0) (acts: list (act b)) : Tot (list (piece b)) (decreases acts) =
  match acts with
  | [] -> []
  | Reads (OSome p) :: rest -> p :: arrived rest
  | _ :: rest -> arrived rest

let rec begins (#b: Type0) (ps qs: list (piece b)) : Tot prop (decreases ps) =
  match ps, qs with
  | [], _ -> True
  | p :: ps', q :: qs' -> p == q /\ begins ps' qs'
  | _, [] -> False

/// Reads that take every piece of a body, and then its end.
let rec reading_out (#b: Type0) (ps: list (piece b)) : Tot (list (act b)) (decreases ps) =
  match ps with
  | [] -> [Reads ONone]
  | p :: rest -> Reads (OSome p) :: reading_out rest

/// What a reader that hands on everything says to them.
let rec all_of (#b: Type0) (ps: list (piece b)) : Tot (list (said b)) (decreases ps) =
  match ps with
  | [] -> [SEnd]
  | p :: rest -> SPiece p :: all_of rest

(* ---- after the end, and after the close -------------------------------------------------------------- *)

let rec closed_hands_nothing (#b: Type0) (acts: list (act b))
  : Lemma
    (ensures handed (told_of Closed acts) == [] /\ refused (told_of Closed acts) == false)
    (decreases acts)
  =
  match acts with
  | [] -> ()
  | _ :: rest -> closed_hands_nothing rest

let rec ended_hands_nothing (#b: Type0) (acts: list (act b))
  : Lemma
    (ensures handed (told_of Ended acts) == [] /\ refused (told_of Ended acts) == false)
    (decreases acts)
  =
  match acts with
  | [] -> ()
  | Answered :: rest -> closed_hands_nothing rest
  | _ :: rest -> ended_hands_nothing rest

/// **Once a body was refused, or the request answered, nothing more is handed on**, whatever is done then, and no
/// second refusal is given.
let closed_for_good (#b: Type0) (r: reader) (x: act b) (later: list (act b))
  : Lemma
    (requires (on_act r x).says == SPastLimit \/ x == Answered)
    (ensures
      handed (told_of (on_act r x).next later) == [] /\ refused (told_of (on_act r x).next later) == false)
  = closed_hands_nothing later

(* ---- the limit ---------------------------------------------------------------------------------------- *)

/// **What is handed on is within the limit**, for every list of acts.
let rec body_within_limit (#b: Type0) (limit: nat) (acts: list (act b))
  : Lemma (ensures sum (handed (told_of (Open limit) acts)) <= limit) (decreases acts)
  =
  match acts with
  | [] -> ()
  | Answered :: rest -> closed_hands_nothing rest
  | Reads ONone :: rest -> ended_hands_nothing rest
  | Reads (OSome p) :: rest ->
    if p.size <= limit then body_within_limit (limit - p.size) rest else closed_hands_nothing rest

/// **What is handed on is the first of what came**: no piece is changed, left out between two others, or given twice.
let rec handed_in_order (#b: Type0) (limit: nat) (acts: list (act b))
  : Lemma (ensures begins (handed (told_of (Open limit) acts)) (arrived acts)) (decreases acts)
  =
  match acts with
  | [] -> ()
  | Answered :: rest -> closed_hands_nothing rest
  | Reads ONone :: rest -> ended_hands_nothing rest
  | Reads (OSome p) :: rest ->
    if p.size <= limit then handed_in_order (limit - p.size) rest else closed_hands_nothing rest

(* ---- the other half: what is within the limit is handed on ------------------------------------------- *)

#push-options "--fuel 2"

/// **A body within the limit is handed on whole**, piece by piece and then its end.
let rec whole_body_handed_on (#b: Type0) (limit: nat) (ps: list (piece b))
  : Lemma
    (requires sum ps <= limit)
    (ensures told_of (Open limit) (reading_out ps) == all_of ps)
    (decreases ps)
  =
  match ps with
  | [] -> ()
  | p :: rest -> whole_body_handed_on (limit - p.size) rest

/// **A body that is read out is refused exactly where more than the limit came.**
let rec refused_exactly (#b: Type0) (limit: nat) (ps: list (piece b))
  : Lemma
    (ensures refused (told_of (Open limit) (reading_out ps)) == (sum ps > limit))
    (decreases ps)
  =
  match ps with
  | [] -> ()
  | p :: rest ->
    if p.size <= limit then refused_exactly (limit - p.size) rest else ()

#pop-options

/// A refusal is never given for less, whatever else was done: a reader that was closed early refuses nothing.
let rec refused_only_past_the_limit (#b: Type0) (limit: nat) (acts: list (act b))
  : Lemma
    (ensures refused (told_of (Open limit) acts) ==> sum (arrived acts) > limit)
    (decreases acts)
  =
  match acts with
  | [] -> ()
  | Answered :: rest -> closed_hands_nothing rest
  | Reads ONone :: rest -> ended_hands_nothing rest
  | Reads (OSome p) :: rest ->
    if p.size <= limit then refused_only_past_the_limit (limit - p.size) rest else ()
