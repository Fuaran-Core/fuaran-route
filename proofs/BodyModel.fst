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

/// The model of the body reader: what is handed on of the pieces a server gives, under the limit of a row. Definitions
/// only; what is proved about them is in `BodyTheorems.fst`.
///
/// A piece has a content and a size. The content is any value and is carried, never read, so that a piece that is
/// dropped, changed or handed on twice is seen. Sizes are natural numbers without a largest one.
module BodyModel

open RouteModel

#set-options "--fuel 1 --ifuel 1"

type piece (b: Type0) = {
  content: b;
  size: nat;
}

/// The reader of one request: open, with what is left of the limit; at the end of the body; or closed, because more
/// than the limit came or because the request was answered.
type reader =
  | Open : left: nat -> reader
  | Ended
  | Closed

/// What happens to a reader. A handler reads, and the server has a piece for it or has the end. Or the request is
/// answered, by the handler, by the time limit or by a refusal.
type act (b: Type0) =
  | Reads : came: opt (piece b) -> act b
  | Answered

/// What a read is told.
type said (b: Type0) =
  | SPiece : handed_on: piece b -> said b
  | SEnd
  | SPastLimit
  | SStopped
  | SNothing

type body_step (b: Type0) = {
  next: reader;
  says: said b;
}

/// One act. The size of a piece is compared with what is left and then taken from it, so nothing is added up. A piece
/// that goes past what is left is not handed on, in whole or in part, and closes the reader.
let on_act (#b: Type0) (r: reader) (x: act b) : Tot (body_step b) =
  match x, r with
  | Answered, _ -> { next = Closed; says = SNothing }
  | Reads _, Closed -> { next = Closed; says = SStopped }
  | Reads _, Ended -> { next = Ended; says = SEnd }
  | Reads ONone, Open _ -> { next = Ended; says = SEnd }
  | Reads (OSome p), Open left ->
    if p.size <= left then { next = Open (left - p.size); says = SPiece p }
    else { next = Closed; says = SPastLimit }

/// What is said to a list of acts, in order.
let rec told_of (#b: Type0) (r: reader) (acts: list (act b)) : Tot (list (said b)) (decreases acts) =
  match acts with
  | [] -> []
  | x :: rest ->
    let s = on_act r x in
    s.says :: told_of s.next rest
