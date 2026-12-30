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

/// The model of the replay record: what is kept of one keyed call, and the change that begin, complete and abandon
/// make to it. Definitions only; what is proved about them is in `ReplayTheorems.fst`.
///
/// An act is given the record it finds and answers the record it leaves, so a store that applies one inside a
/// transaction, or under a lock, is a store this describes. An instant is a number of ticks and is given: nothing
/// here reads a clock. A digest is a text and an attempt is a number; each is compared and nothing else.
module ReplayModel

open RouteModel

#set-options "--fuel 1 --ifuel 1"

(* ---- the key and the scope ------------------------------------------------------------------------- *)

/// An ASCII letter, a digit, `-`, `.`, `_` or `~`.
let is_key_unit (c: int) : Tot bool =
  is_digit c || is_upper c || is_lower c || c = 45 || c = 46 || c = 95 || c = 126

let rec all_key_units (s: text) : Tot bool (decreases s) =
  match s with
  | [] -> true
  | c :: rest -> is_key_unit c && all_key_units rest

/// Whether a text is a client's key: 1 to 256 units of the kind above.
let is_replay_key (s: text) : Tot bool = len s >= 1 && len s <= 256 && all_key_units s

/// Whether a text names a caller: it holds a unit above U+0020.
let rec is_replay_scope (s: text) : Tot bool (decreases s) =
  match s with
  | [] -> false
  | c :: rest -> c > 32 || is_replay_scope rest

(* ---- the bytes a digest is taken over --------------------------------------------------------------- *)

/// Two bytes for each unit, the high one first.
let rec unit_bytes (s: text) : Tot (list int) (decreases s) =
  match s with
  | [] -> []
  | c :: rest -> (c / 256) :: (c % 256) :: unit_bytes rest

/// A number in so many bytes, the high one first, before `rest`.
let rec number_bytes (places: nat) (n: int) (rest: list int) : Tot (list int) (decreases places) =
  if places = 0 then rest else number_bytes (places - 1) (n / 256) ((n % 256) :: rest)

/// Bytes with their number before them, in eight bytes, and then `rest`.
let counted (bytes rest: list int) : Tot (list int) = number_bytes 8 (len bytes) (append bytes rest)

/// `route-replay-1`, in ASCII: which form of digest this is.
let digest_mark : list int = [114; 111; 117; 116; 101; 45; 114; 101; 112; 108; 97; 121; 45; 49]

/// What a digest is taken over: the mark, what is called, and the arguments, each counted.
let digest_input (called: text) (arguments: list int) : Tot (list int) =
  counted digest_mark (counted (unit_bytes called) (counted arguments []))

(* ---- instants -------------------------------------------------------------------------------------- *)

/// The last instant the library's clock can hold: the last tick of the year 9999.
let last_instant : int = 3155378975999999999

/// The instant a duration after another. A duration of nothing or less is nothing, and no instant is past the last.
let later (now duration: int) : Tot int =
  if duration <= 0 then now else if now + duration > last_instant then last_instant else now + duration

(* ---- the record ------------------------------------------------------------------------------------ *)

/// What is kept of a keyed call. Absent is `ONone` of it. An attempt in flight is overdue from its deadline. A record
/// is no more than an absent one from its end; an attempt's end is its deadline, or later where a time was chosen for
/// which the outcome is unknown.
type replay_record (r: Type0) =
  | InFlight : digest: text -> attempt: int -> deadline: int -> ends: int -> replay_record r
  | Stored : digest: text -> reply: r -> ends: int -> replay_record r

let digest_of (#r: Type0) (kept: replay_record r) : Tot text =
  match kept with
  | InFlight d _ _ _ -> d
  | Stored d _ _ -> d

let end_of (#r: Type0) (kept: replay_record r) : Tot int =
  match kept with
  | InFlight _ _ _ e -> e
  | Stored _ _ e -> e

/// The record found, unless it has ended.
let standing (#r: Type0) (now: int) (found: opt (replay_record r)) : Tot (opt (replay_record r)) =
  match found with
  | ONone -> ONone
  | OSome kept -> if now >= end_of kept then ONone else found

(* ---- begin ---------------------------------------------------------------------------------------- *)

/// What a second attempt is told while the first is in flight.
type while_in_flight =
  | BWait
  | BRefuse

/// What follows when an attempt's time has passed and it has said nothing.
type when_overdue =
  | URunAgain
  | UUnknown : keep_for: int -> when_overdue

/// A keyed call, as begin is asked about it.
type replay_call = {
  digest: text;
  meanwhile: while_in_flight;
  attempt_time: int;
  overdue: when_overdue;
}

type replay_outcome (r: Type0) =
  | ORun : attempt: int -> replay_outcome r
  | OReply : reply: r -> replay_outcome r
  | OWait
  | OInFlight
  | OUnknown
  | OOtherCall

/// The record an act leaves, and what it answers.
type step (r: Type0) (s: Type0) = {
  next: opt (replay_record r);
  says: s;
}

let deadline_of (c: replay_call) (now: int) : Tot int = later now c.attempt_time

let attempt_end (c: replay_call) (now: int) : Tot int =
  match c.overdue with
  | URunAgain -> deadline_of c now
  | UUnknown keep_for -> later (deadline_of c now) keep_for

/// Begin: run, and be in flight, where nothing stands under the key; otherwise say what stands, and leave it. The
/// digest is compared before anything else is read of the record.
let on_begin (#r: Type0) (c: replay_call) (attempt: int) (now: int) (found: opt (replay_record r))
  : Tot (step r (replay_outcome r)) =
  match standing now found with
  | ONone ->
    { next = OSome (InFlight c.digest attempt (deadline_of c now) (attempt_end c now)); says = ORun attempt }
  | OSome kept ->
    { next = found;
      says =
        (if digest_of kept <> c.digest then OOtherCall
         else
           match kept with
           | Stored _ reply _ -> OReply reply
           | InFlight _ _ deadline _ ->
             if now >= deadline then OUnknown
             else
               match c.meanwhile with
               | BWait -> OWait
               | BRefuse -> OInFlight) }

(* ---- complete and abandon ------------------------------------------------------------------------- *)

/// The digest under which an attempt is in flight, where it still is.
let held_by (#r: Type0) (attempt: int) (now: int) (found: opt (replay_record r)) : Tot (opt text) =
  match standing now found with
  | OSome (InFlight d a _ _) -> if a = attempt then OSome d else ONone
  | _ -> ONone

/// Complete: keep the reply for a time, where the attempt still holds the record. The answer says whether it did.
let on_complete (#r: Type0) (attempt: int) (reply: r) (keep_for: int) (now: int) (found: opt (replay_record r))
  : Tot (step r bool) =
  match held_by attempt now found with
  | OSome d -> { next = OSome (Stored d reply (later now keep_for)); says = true }
  | ONone -> { next = found; says = false }

/// Abandon: forget the attempt, where it still holds the record. The answer says whether it did.
let on_abandon (#r: Type0) (attempt: int) (now: int) (found: opt (replay_record r)) : Tot (step r bool) =
  match held_by attempt now found with
  | OSome _ -> { next = ONone; says = true }
  | ONone -> { next = found; says = false }
