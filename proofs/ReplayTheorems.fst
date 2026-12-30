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

/// What is proved about `ReplayModel`. Checked, never extracted.
///
///   1. `single_run`: between two runs of one key the first attempt gave up, or what it left has ended.
///   2. `run_stands`: until then every other begin is told exactly what the first attempt's record says.
///   3. `other_call_refused`: another digest is refused by any record that stands.
///   4. `late_act_changes_nothing`, `superseded_never_holds`: an attempt that does not hold the record changes nothing.
///   5. `reply_is_the_runs`: a reply answered is the one the attempt last told to run completed with.
///   6. `ended_is_absent`: a record that has ended is as none, so a store may remove it.
///   7. `keys_apart`: what is done under one key is nothing to another.
///   8. `digest_input_exact`: two calls have one digest input only if they are one call.
module ReplayTheorems

open RouteModel
open ReplayModel

#set-options "--fuel 1 --ifuel 1"

(* ---- acts, and what a list of them leaves ----------------------------------------------------------- *)

/// An act on the record of one key. `ARemove` is a store's own: it takes away a record that has ended.
type act (r: Type0) =
  | ABegin : call: replay_call -> attempt: int -> now: int -> act r
  | AComplete : attempt: int -> reply: r -> keep_for: int -> now: int -> act r
  | AAbandon : attempt: int -> now: int -> act r
  | ARemove : now: int -> act r

type said (r: Type0) =
  | SBegin : outcome: replay_outcome r -> said r
  | SHeld : held: bool -> said r
  | SRemoved : removed: bool -> said r

let perform (#r: Type0) (x: act r) (found: opt (replay_record r)) : Tot (step r (said r)) =
  match x with
  | ABegin c a now -> let s = on_begin c a now found in { next = s.next; says = SBegin s.says }
  | AComplete a v k now -> let s = on_complete a v k now found in { next = s.next; says = SHeld s.says }
  | AAbandon a now -> let s = on_abandon a now found in { next = s.next; says = SHeld s.says }
  | ARemove now ->
    if OSome? found && ONone? (standing now found) then { next = ONone; says = SRemoved true }
    else { next = found; says = SRemoved false }

let instant_of (#r: Type0) (x: act r) : Tot int =
  match x with
  | ABegin _ _ now -> now
  | AComplete _ _ _ now -> now
  | AAbandon _ now -> now
  | ARemove now -> now

/// The record a list of acts leaves. **A list of acts has the latest first.**
let rec left (#r: Type0) (start: opt (replay_record r)) (acts: list (act r))
  : Tot (opt (replay_record r)) (decreases acts) =
  match acts with
  | [] -> start
  | x :: earlier -> (perform x (left start earlier)).next

/// The instants do not decrease, and none is after `now`.
let rec in_order (#r: Type0) (acts: list (act r)) (now: int) : Tot bool (decreases acts) =
  match acts with
  | [] -> true
  | x :: earlier -> instant_of x <= now && in_order earlier (instant_of x)

/// No begin among the acts was given this attempt.
let rec not_given (#r: Type0) (a: int) (acts: list (act r)) : Tot bool (decreases acts) =
  match acts with
  | [] -> true
  | ABegin _ b _ :: earlier -> b <> a && not_given a earlier
  | _ :: earlier -> not_given a earlier

(* ---- when a begin is told to run ------------------------------------------------------------------- *)

/// **Run is answered exactly where nothing stands.** So never while an attempt is in flight, and never while a reply
/// is kept: over any record, whether or not a list of acts could leave it.
let runs_exactly (#r: Type0) (c: replay_call) (a: int) (now: int) (found: opt (replay_record r))
  : Lemma
    ((on_begin c a now found).says == ORun a <==>
     (match found with
      | ONone -> True
      | OSome kept -> now >= end_of kept)) = ()

(* ---- the first run, and what comes after it --------------------------------------------------------- *)

/// Whether an attempt abandoned the record while it held it.
let rec gave_up (#r: Type0) (start: opt (replay_record r)) (a: int) (acts: list (act r))
  : Tot bool (decreases acts) =
  match acts with
  | [] -> false
  | AAbandon b now :: earlier ->
    (b = a && OSome? (held_by b now (left start earlier))) || gave_up start a earlier
  | _ :: earlier -> gave_up start a earlier

/// The end of the reply an attempt completed with while it held the record, where it did.
let rec reply_end (#r: Type0) (start: opt (replay_record r)) (a: int) (acts: list (act r))
  : Tot (opt int) (decreases acts) =
  match acts with
  | [] -> ONone
  | AComplete b _ keep_for now :: earlier ->
    if b = a && OSome? (held_by b now (left start earlier)) then OSome (later now keep_for)
    else reply_end start a earlier
  | _ :: earlier -> reply_end start a earlier

let holder (#r: Type0) (found: opt (replay_record r)) : Tot (opt int) =
  match found with
  | OSome (InFlight _ a _ _) -> OSome a
  | _ -> ONone

/// The record as an attempt told to run found it made.
let run_record (#r: Type0) (c: replay_call) (a: int) (t: int) : Tot (opt (replay_record r)) =
  OSome (InFlight c.digest a (deadline_of c t) (attempt_end c t))

/// What the record can be after the first run and any acts: the attempt gave it up; or it is as the run left it; or
/// it is the reply the attempt completed with; or what the attempt left has ended.
let rec after_a_run (#r: Type0) (c: replay_call) (a: int) (t: int) (acts: list (act r)) (now: int)
  : Lemma (requires in_order acts now && not_given a acts)
    (ensures
      (let first = run_record #r c a t in
        let found = left first acts in
        gave_up first a acts \/
        (match reply_end first a acts with
         | ONone -> found == first \/ (now >= attempt_end c t /\ holder found =!= OSome a)
         | OSome ends ->
           (OSome? found /\ Stored? (OSome?.item found) /\ digest_of (OSome?.item found) == c.digest /\
            end_of (OSome?.item found) == ends) \/
           (now >= ends /\ holder found =!= OSome a)))) (decreases acts) =
  match acts with
  | [] -> ()
  | x :: earlier -> after_a_run #r c a t earlier (instant_of x)

/// **A single run.** An attempt is told to run, over any record; then come any acts, by any attempts, late ones among
/// them, and removals by the store, at instants that do not decrease. If a later begin is told to run, then the first
/// attempt gave the record up while it held it; or the later begin is at or after the end of the reply the first
/// attempt completed with; or, where it completed with none, at or after the end of the attempt, which is its
/// deadline and the time the first call chose for an unknown outcome.
let single_run (#r: Type0) (c1 c2: replay_call) (a1 a2 t1 t2: int) (start: opt (replay_record r)) (acts: list (act r))
  : Lemma
    (requires
      in_order acts t2 && not_given a1 acts /\ (on_begin c1 a1 t1 start).says == ORun a1 /\
      (on_begin c2 a2 t2 (left (on_begin c1 a1 t1 start).next acts)).says == ORun a2)
    (ensures
      (let first = (on_begin c1 a1 t1 start).next in
        gave_up first a1 acts \/
        t2 >= (match reply_end first a1 acts with
               | ONone -> attempt_end c1 t1
               | OSome ends -> ends))) =
  runs_exactly c1 a1 t1 start;
  after_a_run #r c1 a1 t1 acts t2

/// **A run stands until it is over.** Until the attempt gives up, completes, or comes to its end, every begin finds
/// its record as it was made. So another digest is refused; the same digest is told that the first is in flight,
/// before the deadline, and that its outcome is unknown from the deadline on; and none is told to run. Under the choice
/// of an unknown outcome, then, the passing of the deadline by itself never lets a second attempt run.
let run_stands (#r: Type0) (c1 c2: replay_call) (a1 a2 t1 t2: int) (start: opt (replay_record r)) (acts: list (act r))
  : Lemma
    (requires
      in_order acts t2 && not_given a1 acts /\ (on_begin c1 a1 t1 start).says == ORun a1 /\
      (let first = (on_begin c1 a1 t1 start).next in
        not (gave_up first a1 acts) && ONone? (reply_end first a1 acts) && t2 < attempt_end c1 t1))
    (ensures
      (let first = (on_begin c1 a1 t1 start).next in
        let s = on_begin c2 a2 t2 (left first acts) in
        s.next == first /\
        s.says ==
        (if c2.digest <> c1.digest then OOtherCall
         else if t2 >= deadline_of c1 t1 then OUnknown
         else if BWait? c2.meanwhile then OWait
         else OInFlight))) =
  runs_exactly c1 a1 t1 start;
  after_a_run #r c1 a1 t1 acts t2

(* ---- another call under the key --------------------------------------------------------------------- *)

/// **Another digest is refused.** Over any record that has not ended, in flight, overdue or stored, a begin with
/// another digest is told that the key is another call's, and changes nothing. It is not told to run, to wait, or what
/// the reply was.
let other_call_refused (#r: Type0) (c: replay_call) (a: int) (now: int) (kept: replay_record r)
  : Lemma (requires now < end_of kept /\ digest_of kept <> c.digest)
    (ensures
      (let s = on_begin c a now (OSome kept) in
        s.says == OOtherCall /\ s.next == OSome kept)) = ()

(* ---- an attempt that does not hold the record -------------------------------------------------------- *)

/// **Who holds the record can change it, and nobody else.** Over any record: where it is in flight by this attempt and
/// has not ended, complete leaves the reply under the digest the attempt began with, and abandon leaves nothing.
/// Anywhere else both leave the record as it was, and say so.
let late_act_changes_nothing
  (#r: Type0) (a: int) (reply: r) (keep_for now: int) (found: opt (replay_record r))
  : Lemma
    (let completed = on_complete a reply keep_for now found in
      let abandoned = on_abandon a now found in
      match found with
      | OSome (InFlight d b _ ends) ->
        if a = b && now < ends then
          completed.says /\ completed.next == OSome (Stored d reply (later now keep_for)) /\ abandoned.says /\
          abandoned.next == ONone
        else not completed.says /\ completed.next == found /\ not abandoned.says /\ abandoned.next == found
      | _ -> not completed.says /\ completed.next == found /\ not abandoned.says /\ abandoned.next == found) = ()

let rec never_holder (#r: Type0) (a: int) (start: opt (replay_record r)) (acts: list (act r))
  : Lemma (requires holder start =!= OSome a /\ not_given a acts) (ensures holder (left start acts) =!= OSome a)
    (decreases acts) =
  match acts with
  | [] -> ()
  | _ :: earlier -> never_holder a start earlier

/// **An attempt that was overtaken holds nothing.** Once another attempt has been told to run, whatever is done after
/// it and at whatever instant, the earlier attempt neither stores a reply nor clears the record.
let superseded_never_holds
  (#r: Type0) (c: replay_call) (a b: int) (t now: int) (reply: r) (keep_for: int) (start: opt (replay_record r))
  (acts: list (act r))
  : Lemma (requires a <> b /\ (on_begin c b t start).says == ORun b /\ not_given a acts)
    (ensures
      (let found = left (on_begin c b t start).next acts in
        let completed = on_complete a reply keep_for now found in
        let abandoned = on_abandon a now found in
        not completed.says /\ completed.next == found /\ not abandoned.says /\ abandoned.next == found)) =
  runs_exactly c b t start;
  never_holder a (on_begin c b t start).next acts

(* ---- the reply that is answered --------------------------------------------------------------------- *)

/// Whether an act changed the record: a begin told to run, an act by the attempt that held it, or a removal.
let changed (#r: Type0) (x: act r) (found: opt (replay_record r)) : Tot bool =
  match (perform x found).says with
  | SBegin (ORun _) -> true
  | SHeld held -> held
  | SRemoved removed -> removed
  | _ -> false

type change (r: Type0) = {
  made_by: act r;
  before: list (act r);
}

/// The last act that changed the record, with the acts before it.
let rec last_change (#r: Type0) (acts: list (act r)) : Tot (opt (change r)) (decreases acts) =
  match acts with
  | [] -> ONone
  | x :: earlier ->
    if changed x (left ONone earlier) then OSome ({ made_by = x; before = earlier }) else last_change earlier

let rec left_by_last_change (#r: Type0) (acts: list (act r))
  : Lemma
    (ensures
      (match last_change acts with
       | ONone -> left ONone acts == ONone
       | OSome ch ->
         changed ch.made_by (left ONone ch.before) /\
         left ONone acts == (perform ch.made_by (left ONone ch.before)).next)) (decreases acts) =
  match acts with
  | [] -> ()
  | x :: earlier -> left_by_last_change earlier

/// **The reply answered is the run's.** After any acts on a key that began with nothing kept, where a begin is
/// answered with a reply: the last change was a complete with that reply, which is still kept; the change before it
/// was a begin, by the same attempt and under the digest now presented, and it was told to run.
let reply_is_the_runs (#r: Type0) (c: replay_call) (a now: int) (acts: list (act r)) (reply: r)
  : Lemma (requires (on_begin c a now (left ONone acts)).says == OReply reply)
    (ensures
      (match last_change acts with
       | OSome ({ made_by = AComplete b given keep_for t; before = before }) ->
         given == reply /\ now < later t keep_for /\
         (match last_change before with
          | OSome ({ made_by = ABegin c1 b1 t1; before = before1 }) ->
            b1 == b /\ c1.digest == c.digest /\ (on_begin c1 b1 t1 (left ONone before1)).says == ORun b
          | _ -> False)
       | _ -> False)) =
  left_by_last_change acts;
  match last_change acts with
  | ONone -> ()
  | OSome ch -> left_by_last_change ch.before

(* ---- a record that has ended ------------------------------------------------------------------------ *)

/// **A record that has ended is as none.** From its end on, begin does and answers what it would with nothing kept, and
/// complete and abandon answer that the attempt holds nothing. So whether a store has removed the record yet cannot be
/// told from any answer, unless the clock runs backwards.
let ended_is_absent
  (#r: Type0) (c: replay_call) (a: int) (reply: r) (keep_for ended now: int) (found: opt (replay_record r))
  : Lemma (requires standing ended found == ONone /\ ended <= now)
    (ensures
      on_begin c a now found == on_begin c a now ONone /\ not (on_complete a reply keep_for now found).says /\
      not (on_complete a reply keep_for now (ONone #(replay_record r))).says /\ not (on_abandon a now found).says /\
      not (on_abandon a now (ONone #(replay_record r))).says) = ()

(* ---- one key and another ---------------------------------------------------------------------------- *)

type record_id = {
  scope: text;
  key: text;
}

/// A store: the record under each scope and key.
type store (r: Type0) = record_id -> Tot (opt (replay_record r))

type placed (r: Type0) = {
  under: record_id;
  what: act r;
}

/// What a list of acts under many keys leaves in a store, the latest first.
let rec store_left (#r: Type0) (start: store r) (acts: list (placed r)) : Tot (store r) (decreases acts) =
  match acts with
  | [] -> start
  | x :: earlier ->
    let found = store_left start earlier in
    fun id -> if id = x.under then (perform x.what (found id)).next else found id

/// The acts under one key, in their order.
let rec acts_under (#r: Type0) (id: record_id) (acts: list (placed r)) : Tot (list (act r)) (decreases acts) =
  match acts with
  | [] -> []
  | x :: earlier -> if x.under = id then x.what :: acts_under id earlier else acts_under id earlier

/// **One key is nothing to another.** However acts under many keys are mixed, what is left under one, and so what any
/// act under it is answered, is what its own acts leave. Two keys are one only where scope and key are both equal.
let rec keys_apart (#r: Type0) (start: store r) (acts: list (placed r)) (id: record_id)
  : Lemma (ensures store_left start acts id == left (start id) (acts_under id acts)) (decreases acts) =
  match acts with
  | [] -> ()
  | _ :: earlier -> keys_apart start earlier id

(* ---- the bytes a digest is taken over ---------------------------------------------------------------- *)

let rec append_inverse (xs ys xs' ys': list int)
  : Lemma (requires len xs == len ys /\ append xs xs' == append ys ys') (ensures xs == ys /\ xs' == ys')
    (decreases xs) =
  match xs, ys with
  | _ :: xs1, _ :: ys1 -> append_inverse xs1 ys1 xs' ys'
  | _ -> ()

/// The numbers below this can be written in so many bytes.
let rec bound (places: nat) : Tot pos = if places = 0 then 1 else 256 * bound (places - 1)

let rec number_inverse (places: nat) (n m: nat) (rest rest': list int)
  : Lemma
    (requires n < bound places /\ m < bound places /\ number_bytes places n rest == number_bytes places m rest')
    (ensures n == m /\ rest == rest') (decreases places) =
  if places = 0 then ()
  else number_inverse (places - 1) (n / 256) (m / 256) ((n % 256) :: rest) ((m % 256) :: rest')

let counted_inverse (bytes bytes' rest rest': list int)
  : Lemma
    (requires len bytes < bound 8 /\ len bytes' < bound 8 /\ counted bytes rest == counted bytes' rest')
    (ensures bytes == bytes' /\ rest == rest') =
  number_inverse 8 (len bytes) (len bytes') (append bytes rest) (append bytes' rest');
  append_inverse bytes bytes' rest rest'

let rec unit_bytes_inverse (s s': text)
  : Lemma (requires unit_bytes s == unit_bytes s') (ensures s == s') (decreases s) =
  match s, s' with
  | _ :: rest, _ :: rest' -> unit_bytes_inverse rest rest'
  | _ -> ()

/// **One input, one call.** Two calls whose digests are taken over the same bytes are of the same thing with the same
/// arguments. So a key used again for another method, or for other arguments, presents another digest, unless SHA-256
/// gives two inputs one.
let digest_input_exact (called called': text) (arguments arguments': list int)
  : Lemma
    (requires
      len (unit_bytes called) < bound 8 /\ len (unit_bytes called') < bound 8 /\ len arguments < bound 8 /\
      len arguments' < bound 8 /\ digest_input called arguments == digest_input called' arguments')
    (ensures called == called' /\ arguments == arguments') =
  let after (c: text) (a: list int) = counted (unit_bytes c) (counted a []) in
  assert_norm (len digest_mark < bound 8);
  counted_inverse digest_mark digest_mark (after called arguments) (after called' arguments');
  counted_inverse (unit_bytes called) (unit_bytes called') (counted arguments []) (counted arguments' []);
  counted_inverse arguments arguments' [] [];
  unit_bytes_inverse called called'
