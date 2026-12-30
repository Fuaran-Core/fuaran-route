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

/// What is proved about `RouteModel`. Checked, never extracted.
///
///   1. `overlap_exact`: the overlap check answers a request exactly when some request matches both rows.
///   2. `refuses_every_collision`: validation names two rows exactly when some request matches both.
///   3. `one_row_or_none`: in a valid surface at most one row matches a request, and the surface stays valid
///      and answers alike under every permutation of its rows.
///   4. `fallback_answers_last`: what the fallback answers, exactly.
///   5. `capture_spec`: the capture with text around it, position by position.
///   6. `read_write` and `write_read`: the text form and the pattern determine each other.
module RouteTheorems

open RouteModel

#set-options "--fuel 1 --ifuel 1"

(* ---- positions ------------------------------------------------------------------------------------ *)

/// The unit at a position, or -1 past the end.
let rec at (s: text) (i: int) : Tot int (decreases s) =
  match s with
  | [] -> -1
  | c :: rest -> if i = 0 then c else at rest (i - 1)

let rec len_append (#a: Type0) (xs ys: list a)
  : Lemma (ensures len (append xs ys) = len xs + len ys) (decreases xs) [SMTPat (len (append xs ys))] =
  match xs with
  | [] -> ()
  | _ :: rest -> len_append rest ys

let rec at_append (xs ys: text) (i: nat)
  : Lemma (ensures at (append xs ys) i = (if i < len xs then at xs i else at ys (i - len xs)))
    (decreases xs) [SMTPat (at (append xs ys) i)] =
  match xs with
  | [] -> ()
  | _ :: rest -> if i = 0 then () else at_append rest ys (i - 1)

let rec len_drop (n: int) (s: text)
  : Lemma (ensures len (drop n s) = (if n <= 0 then len s else if n >= len s then 0 else len s - n))
    (decreases s) [SMTPat (len (drop n s))] =
  match s with
  | [] -> ()
  | _ :: rest -> if n <= 0 then () else len_drop (n - 1) rest

let rec len_take (n: int) (s: text)
  : Lemma (ensures len (take n s) = (if n <= 0 then 0 else if n >= len s then len s else n))
    (decreases s) [SMTPat (len (take n s))] =
  match s with
  | [] -> ()
  | _ :: rest -> if n <= 0 then () else len_take (n - 1) rest

let rec at_drop (n: nat) (s: text) (i: nat)
  : Lemma (ensures at (drop n s) i = at s (i + n)) (decreases s) [SMTPat (at (drop n s) i)] =
  match s with
  | [] -> ()
  | _ :: rest -> if n = 0 then () else at_drop (n - 1) rest i

let rec at_take (n: nat) (s: text) (i: nat)
  : Lemma (requires i < n) (ensures at (take n s) i = at s i) (decreases s) [SMTPat (at (take n s) i)] =
  match s with
  | [] -> ()
  | _ :: rest -> if i = 0 then () else at_take (n - 1) rest (i - 1)

let rec zeros_spec (n: nat)
  : Lemma (ensures len (zeros n) = n /\ (forall (i: nat). i < n ==> at (zeros n) i = 48)) (decreases n) =
  if n = 0 then ()
  else begin
    zeros_spec (n - 1);
    assert (forall (i: nat). i < n /\ i > 0 ==> at (zeros n) i = at (zeros (n - 1)) (i - 1))
  end

(* ---- matching, position by position ---------------------------------------------------------------- *)

/// `p` stands in `s` from position `o`.
let stands (r: case_rule) (p: text) (s: text) (o: int) : Tot prop =
  0 <= o /\ o + len p <= len s /\ (forall (i: nat). {:pattern (at p i)} i < len p ==> same_unit r (at p i) (at s (o + i)))

/// Every unit of `s` in `[lo, hi)` is one the capture reads.
let reads_from (k: capture) (s: text) (lo hi: int) : Tot prop =
  forall (i: nat). {:pattern (at s i)} lo <= i /\ i < hi ==> reads_unit k (at s i)

let stands_cons (r: case_rule) (x: int) (p: text) (y: int) (s: text)
  : Lemma (stands r (x :: p) (y :: s) 0 <==> (same_unit r x y /\ stands r p s 0)) =
  let p1 = x :: p in
  let s1 = y :: s in
  assert (forall (i: nat). at p i = at p1 (i + 1) /\ at s i = at s1 (i + 1));
  assert (at p1 0 = x /\ at s1 0 = y);
  introduce same_unit r x y /\ stands r p s 0 ==> stands r p1 s1 0
  with introduce forall (i: nat). i < len p1 ==> same_unit r (at p1 i) (at s1 (0 + i))
    with (if i = 0 || i >= len p1 then () else assert (same_unit r (at p (i - 1)) (at s (0 + (i - 1)))));
  introduce stands r p1 s1 0 ==> same_unit r x y /\ stands r p s 0
  with begin
    assert (same_unit r (at p1 0) (at s1 (0 + 0)));
    introduce forall (i: nat). i < len p ==> same_unit r (at p i) (at s (0 + i))
    with (if i < len p then assert (same_unit r (at p1 (i + 1)) (at s1 (0 + (i + 1)))) else ())
  end

let rec same_text_spec (r: case_rule) (p s: text)
  : Lemma (ensures same_text r p s <==> (len p = len s /\ stands r p s 0)) (decreases p) =
  match p, s with
  | x :: p', y :: s' ->
    same_text_spec r p' s';
    stands_cons r x p' y s'
  | _ -> ()

let rec strip_spec (r: case_rule) (p s: text)
  : Lemma
    (ensures (match strip r p s with
      | OSome rest -> stands r p s 0 /\ rest == drop (len p) s
      | ONone -> ~(stands r p s 0)))
    (decreases p) =
  match p, s with
  | x :: p', y :: s' ->
    strip_spec r p' s';
    stands_cons r x p' y s'
  | _ -> ()

/// `s` is a non-empty run the capture reads, then `after`.
let run_then (r: case_rule) (k: capture) (after s: text) : Tot prop =
  len s > len after /\ stands r after s (len s - len after) /\ reads_from k s 0 (len s - len after)

let rec reads_then_spec (r: case_rule) (k: capture) (after s: text)
  : Lemma (ensures reads_then r k after s <==> run_then r k after s) (decreases s) =
  match s with
  | [] -> ()
  | c :: rest ->
    reads_then_spec r k after rest;
    same_text_spec r after rest;
    assert (forall (i: nat). at rest i = at s (i + 1));
    assert (at s 0 = c);
    let o = len s - len after in
    introduce reads_then r k after s ==> run_then r k after s
    with begin
      introduce forall (i: nat). i < len after ==> same_unit r (at after i) (at s (o + i))
      with (if i < len after then assert (same_unit r (at after i) (at rest ((o - 1) + i))) else ());
      introduce forall (i: nat). 0 <= i /\ i < o ==> reads_unit k (at s i)
      with (if i = 0 then () else if i < o then assert (reads_unit k (at rest (i - 1))) else ())
    end;
    introduce run_then r k after s ==> reads_then r k after s
    with begin
      assert (reads_unit k (at s 0));
      introduce forall (i: nat). i < len after ==> same_unit r (at after i) (at rest ((o - 1) + i))
      with (if i < len after then assert (same_unit r (at after i) (at s (o + i))) else ());
      introduce forall (i: nat). 0 <= i /\ i < o - 1 ==> reads_unit k (at rest i)
      with (if i < o - 1 then assert (reads_unit k (at s (i + 1))) else ())
    end

/// The capture with text around it, as the specification states it: the segment begins with the text before,
/// ends with the text after, is longer than the two together, and what lies between is what the capture reads.
let around (r: case_rule) (before: text) (k: capture) (after: text) (s: text) : Tot prop =
  len s > len before + len after /\ stands r before s 0 /\ stands r after s (len s - len after) /\
  reads_from k s (len before) (len s - len after)

let capture_spec (r: case_rule) (before n: text) (k: capture) (after s: text)
  : Lemma (segment_matches r (SCapture before n k after) s <==> around r before k after s) =
  strip_spec r before s;
  match strip r before s with
  | ONone -> ()
  | OSome rest ->
    reads_then_spec r k after rest;
    let b = len before in
    assert (forall (i: nat). at rest i = at s (i + b));
    introduce run_then r k after rest ==> around r before k after s
    with begin
      let o = len s - len after in
      introduce forall (i: nat). i < len after ==> same_unit r (at after i) (at s (o + i))
      with (if i < len after then assert (same_unit r (at after i) (at rest ((o - b) + i))) else ());
      introduce forall (i: nat). b <= i /\ i < o ==> reads_unit k (at s i)
      with (if b <= i && i < o then assert (reads_unit k (at rest (i - b))) else ())
    end;
    introduce around r before k after s ==> run_then r k after rest
    with begin
      let o = len s - len after in
      introduce forall (i: nat). i < len after ==> same_unit r (at after i) (at rest ((o - b) + i))
      with (if i < len after then assert (same_unit r (at after i) (at s (o + i))) else ());
      introduce forall (i: nat). 0 <= i /\ i < o - b ==> reads_unit k (at rest i)
      with (if i < o - b then assert (reads_unit k (at s (i + b))) else ())
    end

(* ---- the overlap of two segments ------------------------------------------------------------------ *)

/// One statement for a literal and a capture: the text before stands at the front, the text after at the end,
/// and what lies between is nothing for a literal and a run the capture reads for a capture.
let fits (r: case_rule) (g: segment) (s: text) : Tot prop =
  let b = len (before_of g) in
  let a = len (after_of g) in
  stands r (before_of g) s 0 /\ stands r (after_of g) s (len s - a) /\
  (match g with
   | SLiteral _ -> len s = b
   | SCapture _ _ k _ -> len s > b + a /\ reads_from k s b (len s - a)
   | STrailing _ -> False)

let fits_spec (r: case_rule) (g: segment) (s: text)
  : Lemma (segment_matches r g s <==> fits r g s) =
  match g with
  | SLiteral t -> same_text_spec r t s
  | SCapture before n k after -> capture_spec r before n k after s
  | STrailing _ -> ()

/// Units a case rule takes as the same are read alike by every capture.
let read_alike (r: case_rule) (k: capture) (a b: int)
  : Lemma (requires same_unit r a b) (ensures reads_unit k a = reads_unit k b) = ()

/// What the candidate holds at each position.
let candidate_unit (g1 g2: segment) (n: nat) (i: nat) : Tot int =
  if i < len (before_of g1) then at (before_of g1) i
  else if i >= n - len (after_of g1) then at (after_of g1) (i - (n - len (after_of g1)))
  else if i < len (before_of g2) then at (before_of g2) i
  else if i >= n - len (after_of g2) then at (after_of g2) (i - (n - len (after_of g2)))
  else 48

let room (g: segment) (n: nat) : Tot bool = len (before_of g) <= n && len (after_of g) <= n

let front_spec (p s: text) (i: nat)
  : Lemma (requires len p <= len s)
    (ensures len (over_front p s) = len s /\ at (over_front p s) i = (if i < len p then at p i else at s i)) = ()

let end_spec (q s: text) (i: nat)
  : Lemma (requires len q <= len s /\ i < len s)
    (ensures len (over_end q s) = len s /\
      at (over_end q s) i = (if i < len s - len q then at s i else at q (i - (len s - len q)))) = ()

let candidate_spec (g1 g2: segment) (n: nat) (i: nat)
  : Lemma (requires room g1 n /\ room g2 n /\ i < n)
    (ensures len (candidate g1 g2 n) = n /\ at (candidate g1 g2 n) i = candidate_unit g1 g2 n i) =
  zeros_spec n;
  let l1 = over_end (after_of g2) (zeros n) in
  end_spec (after_of g2) (zeros n) i;
  let l2 = over_front (before_of g2) l1 in
  front_spec (before_of g2) l1 i;
  let l3 = over_end (after_of g1) l2 in
  end_spec (after_of g1) l2 i;
  front_spec (before_of g1) l3 i

/// If some text of length `n` matches both segments, the candidate of length `n` does. The first segment is
/// the one that compares exactly when only one of them does.
#push-options "--fuel 0 --ifuel 1"
let candidate_suffices (r1: case_rule) (g1: segment) (r2: case_rule) (g2: segment) (s: text)
  : Lemma (requires (Exact? r1 \/ IgnoreAsciiCase? r2) /\ fits r1 g1 s /\ fits r2 g2 s)
    (ensures fits r1 g1 (candidate g1 g2 (len s)) /\ fits r2 g2 (candidate g1 g2 (len s))) =
  let n = len s in
  let b1 = before_of g1 in let a1 = after_of g1 in
  let b2 = before_of g2 in let a2 = after_of g2 in
  let c = candidate g1 g2 n in
  if n = 0 then begin
    zeros_spec 0;
    front_spec b2 (over_end a2 (zeros 0)) 0;
    front_spec b1 (over_end a1 (over_front b2 (over_end a2 (zeros 0)))) 0
  end else candidate_spec g1 g2 n 0;
  assert (len c = n);
  let unit_at (i: nat{i < n}) : Lemma (at c i = candidate_unit g1 g2 n i) = candidate_spec g1 g2 n i in
  introduce forall (i: nat). i < len b1 ==> same_unit r1 (at b1 i) (at c (0 + i))
  with (if i < len b1 then unit_at i else ());
  introduce forall (j: nat). j < len a1 ==> same_unit r1 (at a1 j) (at c ((n - len a1) + j))
  with (if j < len a1 then begin
      let p = (n - len a1) + j in
      unit_at p;
      assert (same_unit r1 (at a1 j) (at s ((n - len a1) + j)));
      if p < len b1 then assert (same_unit r1 (at b1 p) (at s (0 + p))) else ()
    end else ());
  introduce forall (i: nat). i < len b2 ==> same_unit r2 (at b2 i) (at c (0 + i))
  with (if i < len b2 then begin
      unit_at i;
      assert (same_unit r2 (at b2 i) (at s (0 + i)));
      if i < len b1 then assert (same_unit r1 (at b1 i) (at s (0 + i)))
      else if i >= n - len a1 then begin
        let j = i - (n - len a1) in
        assert (same_unit r1 (at a1 j) (at s ((n - len a1) + j)))
      end else ()
    end else ());
  introduce forall (j: nat). j < len a2 ==> same_unit r2 (at a2 j) (at c ((n - len a2) + j))
  with (if j < len a2 then begin
      let p = (n - len a2) + j in
      unit_at p;
      assert (same_unit r2 (at a2 j) (at s ((n - len a2) + j)));
      if p < len b1 then assert (same_unit r1 (at b1 p) (at s (0 + p)))
      else if p >= n - len a1 then begin
        let j1 = p - (n - len a1) in
        assert (same_unit r1 (at a1 j1) (at s ((n - len a1) + j1)))
      end
      else if p < len b2 then assert (same_unit r2 (at b2 p) (at s (0 + p)))
      else ()
    end else ());
  let covered (i: nat{i < n}) (k: capture)
    : Lemma (requires reads_unit k (at s i)) (ensures reads_unit k (at c i)) =
    unit_at i;
    if i < len b1 then begin
      assert (same_unit r1 (at b1 i) (at s (0 + i)));
      read_alike r1 k (at b1 i) (at s i)
    end
    else if i >= n - len a1 then begin
      let j = i - (n - len a1) in
      assert (same_unit r1 (at a1 j) (at s ((n - len a1) + j)));
      read_alike r1 k (at a1 j) (at s i)
    end
    else if i < len b2 then begin
      assert (same_unit r2 (at b2 i) (at s (0 + i)));
      read_alike r2 k (at b2 i) (at s i)
    end
    else if i >= n - len a2 then begin
      let j = i - (n - len a2) in
      assert (same_unit r2 (at a2 j) (at s ((n - len a2) + j)));
      read_alike r2 k (at a2 j) (at s i)
    end
    else ()
  in
  let middle (g: segment) (k: capture)
    : Lemma (requires reads_from k s (len (before_of g)) (n - len (after_of g)))
      (ensures reads_from k c (len (before_of g)) (n - len (after_of g))) =
    introduce forall (i: nat). len (before_of g) <= i /\ i < n - len (after_of g) ==> reads_unit k (at c i)
    with (if len (before_of g) <= i && i < n - len (after_of g) then begin
        assert (reads_unit k (at s i));
        covered i k
      end else ())
  in
  (match g1 with | SCapture _ _ k _ -> middle g1 k | _ -> ());
  (match g2 with | SCapture _ _ k _ -> middle g2 k | _ -> ())
#pop-options

/// A text longer than `longest_needed` that matches both segments can be shortened to that length: keep the
/// front and the end, which hold every literal unit of both, and put one `0` between them.
#push-options "--fuel 1 --ifuel 1"
let shorten (g1 g2: segment) (s: text) : Tot text =
  append (take (longer (len (before_of g1)) (len (before_of g2))) s)
    (48 :: drop (len s - longer (len (after_of g1)) (len (after_of g2))) s)

let shorten_fits (r: case_rule) (g g1 g2: segment) (s: text)
  : Lemma
    (requires fits r g s /\ (g == g1 \/ g == g2) /\ len s > longest_needed g1 g2)
    (ensures fits r g (shorten g1 g2 s) /\ len (shorten g1 g2 s) = longest_needed g1 g2) =
  let front = longer (len (before_of g1)) (len (before_of g2)) in
  let tail = longer (len (after_of g1)) (len (after_of g2)) in
  let n = len s in
  let t = shorten g1 g2 s in
  let m = longest_needed g1 g2 in
  let b = before_of g in
  let a = after_of g in
  len_append (take front s) (48 :: drop (n - tail) s);
  len_take front s;
  len_drop (n - tail) s;
  assert (len (48 :: drop (n - tail) s) = 1 + len (drop (n - tail) s));
  assert (len t = m);
  let unit_at (i: nat{i < m})
    : Lemma (at t i = (if i < front then at s i else if i = front then 48 else at s (i + (n - m)))) =
    let kept = drop (n - tail) s in
    let rest = 48 :: kept in
    at_append (take front s) rest i;
    if i < front then at_take front s i
    else if i = front then ()
    else begin
      assert (at rest (i - front) = at kept (i - front - 1));
      at_drop (n - tail) s (i - front - 1)
    end
  in
  introduce forall (i: nat). i < len b ==> same_unit r (at b i) (at t (0 + i))
  with (if i < len b then begin unit_at i; assert (same_unit r (at b i) (at s (0 + i))) end else ());
  introduce forall (j: nat). j < len a ==> same_unit r (at a j) (at t ((m - len a) + j))
  with (if j < len a then begin
      unit_at ((m - len a) + j);
      assert (same_unit r (at a j) (at s ((n - len a) + j)))
    end else ());
  match g with
  | SCapture _ _ k _ ->
    introduce forall (i: nat). len b <= i /\ i < m - len a ==> reads_unit k (at t i)
    with (if len b <= i && i < m - len a then begin
        unit_at i;
        if i < front then assert (reads_unit k (at s i))
        else if i = front then ()
        else assert (reads_unit k (at s (i + (n - m))))
      end else ())
  | _ -> ()
#pop-options

let candidate_under_suffices (r1: case_rule) (g1: segment) (r2: case_rule) (g2: segment) (s: text)
  : Lemma (requires fits r1 g1 s /\ fits r2 g2 s)
    (ensures (let c = candidate_under r1 g1 g2 (len s) in segment_matches r1 g1 c /\ segment_matches r2 g2 c)) =
  let c = candidate_under r1 g1 g2 (len s) in
  (match r1 with
   | Exact -> candidate_suffices r1 g1 r2 g2 s
   | IgnoreAsciiCase -> candidate_suffices r2 g2 r1 g1 s);
  fits_spec r1 g1 c;
  fits_spec r2 g2 c

let rec search_finds (r1: case_rule) (g1: segment) (r2: case_rule) (g2: segment) (n: nat) (s: text)
  : Lemma (requires fits r1 g1 s /\ fits r2 g2 s /\ len s <= n)
    (ensures OSome? (search r1 g1 r2 g2 n)) (decreases n) =
  if len s = n then candidate_under_suffices r1 g1 r2 g2 s
  else search_finds r1 g1 r2 g2 (n - 1) s

let rec search_sound (r1: case_rule) (g1: segment) (r2: case_rule) (g2: segment) (n: nat)
  : Lemma
    (ensures (match search r1 g1 r2 g2 n with
      | OSome c -> segment_matches r1 g1 c /\ segment_matches r2 g2 c
      | ONone -> True))
    (decreases n) =
  if n = 0 then () else search_sound r1 g1 r2 g2 (n - 1)

/// The overlap of two segments is exact: an answer is a text both match, and no answer means there is none.
let segment_overlap_exact (r1: case_rule) (g1: segment) (r2: case_rule) (g2: segment) (s: text)
  : Lemma
    (ensures (match segment_overlap r1 g1 r2 g2 with
      | OSome c -> segment_matches r1 g1 c /\ segment_matches r2 g2 c
      | ONone -> ~(segment_matches r1 g1 s /\ segment_matches r2 g2 s))) =
  let n = longest_needed g1 g2 in
  search_sound r1 g1 r2 g2 n;
  if segment_matches r1 g1 s && segment_matches r2 g2 s then begin
    fits_spec r1 g1 s;
    fits_spec r2 g2 s;
    if len s <= n then search_finds r1 g1 r2 g2 n s
    else begin
      shorten_fits r1 g1 g1 g2 s;
      shorten_fits r2 g2 g1 g2 s;
      search_finds r1 g1 r2 g2 n (shorten g1 g2 s)
    end
  end

(* ---- the overlap of two patterns ------------------------------------------------------------------ *)

let rec same_text_refl (r: case_rule) (a: text) : Lemma (ensures same_text r a a) (decreases a) =
  match a with
  | [] -> ()
  | _ :: rest -> same_text_refl r rest

let rec strip_own (r: case_rule) (p s: text)
  : Lemma (ensures strip r p (append p s) == OSome s) (decreases p) =
  match p with
  | [] -> ()
  | _ :: rest -> strip_own r rest s

/// A trailing capture is the last segment, if there is one.
let rec trailing_last (p: pattern) : Tot bool (decreases p) =
  match p with
  | [] -> true
  | STrailing _ :: rest -> (match rest with | [] -> true | _ -> false)
  | _ :: rest -> trailing_last rest

let rec shape_trailing_last (k: nat) (p: pattern)
  : Lemma (requires shape_defects k p == []) (ensures trailing_last p) (decreases p) =
  match p with
  | [] -> ()
  | STrailing _ :: _ -> ()
  | _ :: rest -> shape_trailing_last (k + 1) rest

let rec example_matches (r: case_rule) (p: pattern)
  : Lemma (requires trailing_last p) (ensures pattern_matches r p (example p)) (decreases p) =
  match p with
  | [] -> ()
  | STrailing _ :: _ -> ()
  | SLiteral t :: rest ->
    same_text_refl r t;
    example_matches r rest
  | SCapture before _ _ after :: rest ->
    strip_own r before (48 :: after);
    same_text_refl r after;
    example_matches r rest

let rec pattern_overlap_sound (r1: case_rule) (p1: pattern) (r2: case_rule) (p2: pattern)
  : Lemma (requires trailing_last p1 /\ trailing_last p2)
    (ensures (match pattern_overlap r1 p1 r2 p2 with
      | OSome segs -> pattern_matches r1 p1 segs /\ pattern_matches r2 p2 segs
      | ONone -> True))
    (decreases p1) =
  match p1, p2 with
  | [], [] -> ()
  | STrailing _ :: _, _ -> example_matches r2 p2
  | _, STrailing _ :: _ -> example_matches r1 p1
  | g1 :: p1', g2 :: p2' ->
    segment_overlap_exact r1 g1 r2 g2 [];
    pattern_overlap_sound r1 p1' r2 p2'
  | _ -> ()

#push-options "--fuel 3 --ifuel 3"
let example_takes_rest (r: case_rule) (p: pattern) (segs: list text)
  : Lemma (requires pattern_matches r p segs /\ takes_rest segs) (ensures takes_rest (example p)) =
  match p with
  | [] -> ()
  | [SLiteral []] ->
    (match segs with
     | [s] -> (match s with | [] -> () | _ -> ())
     | _ -> ())
  | [SLiteral _] -> ()
  | [SCapture before _ _ after] -> len_append before (48 :: after)
  | [STrailing _] -> ()
  | g0 :: g :: rest ->
    assert (Cons? (example (g :: rest)));
    assert (Cons? (example p) /\ Cons? (Cons?.tl (example p)))
#pop-options

let rec pattern_overlap_complete (r1: case_rule) (p1: pattern) (r2: case_rule) (p2: pattern) (segs: list text)
  : Lemma (requires pattern_matches r1 p1 segs /\ pattern_matches r2 p2 segs)
    (ensures OSome? (pattern_overlap r1 p1 r2 p2)) (decreases p1) =
  match p1, p2 with
  | [], [] -> ()
  | STrailing _ :: _, _ -> example_takes_rest r2 p2 segs
  | _, STrailing _ :: _ -> example_takes_rest r1 p1 segs
  | g1 :: p1', g2 :: p2' ->
    (match segs with
     | s :: segs' ->
       segment_overlap_exact r1 g1 r2 g2 s;
       pattern_overlap_complete r1 p1' r2 p2' segs'
     | [] -> ())
  | _ -> ()

(* ---- paths ---------------------------------------------------------------------------------------- *)

let rec all_units (segs: list text) : Tot bool (decreases segs) =
  match segs with
  | [] -> true
  | s :: rest -> path_units s && all_units rest

let rec units_append (a b: text)
  : Lemma (ensures path_units (append a b) = (path_units a && path_units b)) (decreases a)
    [SMTPat (path_units (append a b))] =
  match a with
  | [] -> ()
  | _ :: rest -> units_append rest b

let rec units_drop (n: int) (s: text)
  : Lemma (requires path_units s) (ensures path_units (drop n s)) (decreases s) =
  match s with
  | [] -> ()
  | _ :: rest -> if n <= 0 then () else units_drop (n - 1) rest

let rec units_take (n: int) (s: text)
  : Lemma (requires path_units s) (ensures path_units (take n s)) (decreases s) =
  match s with
  | [] -> ()
  | _ :: rest -> if n <= 0 then () else units_take (n - 1) rest

let rec units_zeros (n: nat) : Lemma (ensures path_units (zeros n)) (decreases n) =
  if n = 0 then () else units_zeros (n - 1)

let literal_units (g: segment) : Tot bool = path_units (before_of g) && path_units (after_of g)

let units_candidate (g1 g2: segment) (n: nat)
  : Lemma (requires literal_units g1 /\ literal_units g2) (ensures path_units (candidate g1 g2 n)) =
  units_zeros n;
  let l0 = zeros n in
  units_take (len l0 - len (after_of g2)) l0;
  let l1 = over_end (after_of g2) l0 in
  units_drop (len (before_of g2)) l1;
  let l2 = over_front (before_of g2) l1 in
  units_take (len l2 - len (after_of g1)) l2;
  let l3 = over_end (after_of g1) l2 in
  units_drop (len (before_of g1)) l3

let rec units_search (r1: case_rule) (g1: segment) (r2: case_rule) (g2: segment) (n: nat)
  : Lemma (requires literal_units g1 /\ literal_units g2)
    (ensures (match search r1 g1 r2 g2 n with | OSome c -> path_units c = true | ONone -> True)) (decreases n) =
  units_candidate g1 g2 n;
  units_candidate g2 g1 n;
  if n = 0 then () else units_search r1 g1 r2 g2 (n - 1)

#push-options "--fuel 3 --ifuel 2"
let rec units_example (k: nat) (p: pattern)
  : Lemma (requires shape_defects k p == []) (ensures all_units (example p)) (decreases p) =
  match p with
  | [] -> ()
  | STrailing _ :: _ -> ()
  | SLiteral _ :: rest -> units_example (k + 1) rest
  | SCapture before _ _ after :: rest ->
    units_append before (48 :: after);
    units_example (k + 1) rest
#pop-options

let rec units_overlap (r1: case_rule) (k1: nat) (p1: pattern) (r2: case_rule) (k2: nat) (p2: pattern)
  : Lemma (requires shape_defects k1 p1 == [] /\ shape_defects k2 p2 == [])
    (ensures (match pattern_overlap r1 p1 r2 p2 with | OSome segs -> all_units segs = true | ONone -> True))
    (decreases p1) =
  match p1, p2 with
  | [], [] -> ()
  | STrailing _ :: _, _ -> units_example k2 p2
  | _, STrailing _ :: _ -> units_example k1 p1
  | g1 :: p1', g2 :: p2' ->
    units_search r1 g1 r2 g2 (longest_needed g1 g2);
    units_overlap r1 (k1 + 1) p1' r2 (k2 + 1) p2'
  | _ -> ()

let rec no_query_append (a b: text)
  : Lemma (ensures no_query (append a b) = (no_query a && no_query b)) (decreases a) =
  match a with
  | [] -> ()
  | _ :: rest -> no_query_append rest b

let rec units_no_query (s: text) : Lemma (requires path_units s) (ensures no_query s) (decreases s) =
  match s with
  | [] -> ()
  | _ :: rest -> units_no_query rest

let rec path_no_query (segs: list text)
  : Lemma (requires all_units segs) (ensures no_query (path_of segs)) (decreases segs) =
  match segs with
  | [] -> ()
  | s :: rest ->
    units_no_query s;
    path_no_query rest;
    no_query_append s (path_of rest)

let rec split_join (s: text) (rest: list text)
  : Lemma (requires path_units s /\ all_units rest) (ensures split (append s (path_of rest)) == s :: rest)
    (decreases %[len rest; len s]) =
  match s with
  | _ :: s' -> split_join s' rest
  | [] ->
    (match rest with
     | [] -> ()
     | t :: rest' -> split_join t rest')

/// The path written from segments is read back as those segments.
let path_round_trip (segs: list text)
  : Lemma (requires all_units segs /\ Cons? segs) (ensures path_segments (path_of segs) == OSome segs) =
  match segs with
  | s :: rest ->
    split_join s rest;
    path_no_query segs

#push-options "--fuel 2 --ifuel 2"
let rec split_units (s: text)
  : Lemma (requires no_query s) (ensures all_units (split s) /\ Cons? (split s)) (decreases s) =
  match s with
  | [] -> ()
  | _ :: rest -> split_units rest
#pop-options

let path_segments_units (t: text)
  : Lemma (match path_segments t with
      | OSome segs -> all_units segs = true /\ Cons? segs
      | ONone -> True) =
  match t with
  | 47 :: rest -> if no_query rest then split_units rest else ()
  | _ -> ()

(* ---- a pattern with a shape defect matches nothing ------------------------------------------------ *)

let rec same_text_units (r: case_rule) (p s: text)
  : Lemma (requires same_text r p s /\ path_units s) (ensures path_units p) (decreases p) =
  match p, s with
  | _ :: p', _ :: s' -> same_text_units r p' s'
  | _ -> ()

let rec strip_units (r: case_rule) (p s: text)
  : Lemma (requires path_units s)
    (ensures (match strip r p s with
      | OSome rest -> path_units p = true /\ path_units rest = true
      | ONone -> True))
    (decreases p) =
  match p, s with
  | _ :: p', _ :: s' -> strip_units r p' s'
  | _ -> ()

let rec reads_then_units (r: case_rule) (k: capture) (after s: text)
  : Lemma (requires reads_then r k after s /\ path_units s) (ensures path_units after) (decreases s) =
  match s with
  | [] -> ()
  | _ :: rest -> if same_text r after rest then same_text_units r after rest else reads_then_units r k after rest

let segment_units (r: case_rule) (g: segment) (s: text)
  : Lemma (requires segment_matches r g s /\ path_units s) (ensures literal_units g) =
  match g with
  | SLiteral t -> same_text_units r t s
  | SCapture before _ k after ->
    strip_units r before s;
    (match strip r before s with
     | OSome rest -> reads_then_units r k after rest
     | ONone -> ())
  | STrailing _ -> ()

let rec matched_has_shape (r: case_rule) (k: nat) (p: pattern) (segs: list text)
  : Lemma (requires pattern_matches r p segs /\ all_units segs) (ensures shape_defects k p == []) (decreases p) =
  match p, segs with
  | STrailing _ :: _, _ -> ()
  | g :: p', s :: segs' ->
    segment_units r g s;
    matched_has_shape r (k + 1) p' segs'
  | _ -> ()

(* ---- the overlap of two rows ---------------------------------------------------------------------- *)

#push-options "--fuel 8 --ifuel 1"
let read_method_text (m: http_method) : Lemma (read_method (method_text m) == OSome m) =
  match m with
  | MGet -> ()
  | MHead -> ()
  | MPost -> ()
  | MPut -> ()
  | MPatch -> ()
  | MDelete -> ()
  | MOptions -> ()
#pop-options

let rec shared_method_spec (xs ys: list http_method) (m: http_method)
  : Lemma
    (ensures (match shared_method xs ys with
      | OSome v -> has_method v xs /\ has_method v ys
      | ONone -> ~(has_method m xs /\ has_method m ys)))
    (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest -> if has_method x ys then () else shared_method_spec rest ys m

/// **The overlap check is exact, over raw requests and for any two rows.** An answer is a request both rows
/// match, so no pair is refused that could not collide; no answer means no request matches both, so no pair
/// that can collide is admitted.
let overlap_exact (#a: Type0) (r1 r2: row a) (q: request)
  : Lemma
    (ensures (match row_overlap r1 r2 with
      | OSome w -> row_matches w r1 /\ row_matches w r2
      | ONone -> ~(row_matches q r1 /\ row_matches q r2))) =
  match matching_of r1.kind, matching_of r2.kind with
  | OSome m1, OSome m2 ->
    let c1 = case_rule_of r1.kind in
    let c2 = case_rule_of r2.kind in
    (match read_method q.verb with
     | OSome v -> shared_method_spec m1.methods m2.methods v
     | ONone -> shared_method_spec m1.methods m2.methods MGet);
    path_segments_units q.target;
    (match path_segments q.target with
     | OSome segs ->
       if pattern_matches c1 m1.path segs && pattern_matches c2 m2.path segs then begin
         matched_has_shape c1 0 m1.path segs;
         matched_has_shape c2 0 m2.path segs;
         pattern_overlap_complete c1 m1.path c2 m2.path segs
       end
     | ONone -> ());
    if shape_ok m1.path && shape_ok m2.path then begin
      shape_trailing_last 0 m1.path;
      shape_trailing_last 0 m2.path;
      pattern_overlap_sound c1 m1.path c2 m2.path;
      units_overlap c1 0 m1.path c2 0 m2.path;
      match shared_method m1.methods m2.methods, pattern_overlap c1 m1.path c2 m2.path with
      | OSome v, OSome segs ->
        read_method_text v;
        path_round_trip segs
      | _ -> ()
    end
  | _ -> ()

(* ---- a surface ------------------------------------------------------------------------------------ *)

let rec append_empty (#a: Type0) (xs ys: list a)
  : Lemma (ensures append xs ys == [] <==> (xs == [] /\ ys == [])) (decreases xs)
    [SMTPat (append xs ys)] =
  match xs with
  | [] -> ()
  | _ :: rest -> append_empty rest ys

/// The element at a position, if there is one.
let rec nth (#a: Type0) (xs: list a) (i: nat) : Tot (opt a) (decreases xs) =
  match xs with
  | [] -> ONone
  | x :: rest -> if i = 0 then OSome x else nth rest (i - 1)

let overlapping (#a: Type0) (r: row a) (r': row a) : Tot bool = OSome? (row_overlap r r')

/// Whether a list of refusals names two rows as able to match one request.
let rec reports (i j: nat) (fs: list refusal) : Tot bool (decreases fs) =
  match fs with
  | [] -> false
  | FOverlap a b _ :: rest -> (a = i && b = j) || reports i j rest
  | _ :: rest -> reports i j rest

let rec reports_append (i j: nat) (xs ys: list refusal)
  : Lemma (ensures reports i j (append xs ys) = (reports i j xs || reports i j ys)) (decreases xs)
    [SMTPat (reports i j (append xs ys))] =
  match xs with
  | [] -> ()
  | _ :: rest -> reports_append i j rest ys

let rec reports_with (#a: Type0) (i: nat) (r: row a) (j: nat) (rest: list (row a)) (x y: nat)
  : Lemma
    (ensures reports x y (overlaps_with i r j rest) <==>
      (x = i /\ y >= j /\ (match nth rest (y - j) with | OSome r' -> overlapping r r' = true | ONone -> False)))
    (decreases rest) =
  match rest with
  | [] -> ()
  | _ :: rest' -> reports_with i r (j + 1) rest' x y

let rec reports_overlaps (#a: Type0) (i: nat) (rows: list (row a)) (x y: nat)
  : Lemma
    (ensures reports x y (overlaps i rows) <==>
      (i <= x /\ x < y /\
        (match nth rows (x - i), nth rows (y - i) with
         | OSome r, OSome r' -> overlapping r r' = true
         | _ -> False)))
    (decreases rows) =
  match rows with
  | [] -> ()
  | r :: rest ->
    reports_with i r (i + 1) rest x y;
    reports_overlaps (i + 1) rest x y

let rec quiet_pattern (i: nat) (ds: list defect) (x y: nat)
  : Lemma (ensures reports x y (refuse_pattern i ds) = false) (decreases ds) =
  match ds with
  | [] -> ()
  | _ :: rest -> quiet_pattern i rest x y

#push-options "--fuel 2 --ifuel 1"
let quiet_row (#a: Type0) (raw: bool) (i: nat) (r: row a) (x y: nat)
  : Lemma (reports x y (row_refusals raw i r) = false) =
  let reason: list refusal =
    match r.requirement with
    | RPublic reason -> if is_written reason then [] else [FNoReason i]
    | RRequire _ -> []
  in
  let handler: list refusal = if is_raw r && not raw then [FRaw i] else [] in
  assert (reports x y reason = false);
  assert (reports x y handler = false);
  reports_append x y reason handler;
  match matching_of r.kind with
  | OSome m ->
    let shape = refuse_pattern i (pattern_defects m.path) in
    let methods: list refusal = match m.methods with | [] -> [FNoMethod i] | _ -> [] in
    quiet_pattern i (pattern_defects m.path) x y;
    assert (reports x y methods = false);
    reports_append x y shape methods;
    reports_append x y (append shape methods) (append reason handler);
    assert (row_refusals raw i r == append (append shape methods) (append reason handler))
  | ONone ->
    reports_append x y [] (append reason handler);
    assert (row_refusals raw i r == append [] (append reason handler))
#pop-options

let rec quiet_rows (#a: Type0) (raw: bool) (i: nat) (rows: list (row a)) (x y: nat)
  : Lemma (ensures reports x y (each_row raw i rows) = false) (decreases rows) =
  match rows with
  | [] -> ()
  | r :: rest ->
    quiet_row raw i r x y;
    quiet_rows raw (i + 1) rest x y

let rec quiet_fallbacks (#a: Type0) (seen: opt nat) (i: nat) (rows: list (row a)) (x y: nat)
  : Lemma (ensures reports x y (second_fallbacks seen i rows) = false) (decreases rows) =
  match rows with
  | [] -> ()
  | r :: rest ->
    if is_fallback r then
      (match seen with
       | ONone -> quiet_fallbacks (OSome i) (i + 1) rest x y
       | OSome _ -> quiet_fallbacks seen (i + 1) rest x y)
    else quiet_fallbacks seen (i + 1) rest x y

let rec quiet_prefix (i: nat) (ds: list prefix_defect) (x y: nat)
  : Lemma (ensures reports x y (refuse_prefix i ds) = false) (decreases ds) =
  match ds with
  | [] -> ()
  | _ :: rest -> quiet_prefix i rest x y

let rec quiet_prefixes (i: nat) (ps: list pattern) (x y: nat)
  : Lemma (ensures reports x y (each_prefix i ps) = false) (decreases ps) =
  match ps with
  | [] -> ()
  | p :: rest ->
    quiet_prefix i (match p with | [] -> [PEmpty] | _ -> prefix_defects 0 p) x y;
    quiet_prefixes (i + 1) rest x y

let rec quiet_repeats_of (i: nat) (p: pattern) (j: nat) (rest: list pattern) (x y: nat)
  : Lemma (ensures reports x y (repeats_of i p j rest) = false) (decreases rest) =
  match rest with
  | [] -> ()
  | _ :: rest' -> quiet_repeats_of i p (j + 1) rest' x y

let rec quiet_repeats (i: nat) (ps: list pattern) (x y: nat)
  : Lemma (ensures reports x y (repeated_prefixes i ps) = false) (decreases ps) =
  match ps with
  | [] -> ()
  | p :: rest ->
    quiet_repeats_of i p (i + 1) rest x y;
    quiet_repeats (i + 1) rest x y

/// Some request matches both rows.
let collide (#a: Type0) (r r': row a) : Tot prop = exists (q: request). row_matches q r /\ row_matches q r'

let overlapping_is_collision (#a: Type0) (r r': row a)
  : Lemma (overlapping r r' = true <==> collide r r') =
  introduce forall (q: request). row_matches q r /\ row_matches q r' ==> overlapping r r' = true
  with overlap_exact r r' q;
  overlap_exact r r' ({ verb = []; target = [] })

/// **Validation names every pair that can match one request, and no other pair.** For any surface, valid or
/// not, and any two positions in order, the full list of refusals names the pair exactly when some request
/// matches both rows. So the list is complete, whatever else is wrong with the surface.
let refuses_every_collision (#a: Type0) (raw: bool) (s: surface a) (i j: nat)
  : Lemma
    (requires i < j)
    (ensures reports i j (refusals raw s) <==>
      (match nth s.rows i, nth s.rows j with
       | OSome r, OSome r' -> collide r r'
       | _ -> False)) =
  quiet_rows raw 0 s.rows i j;
  reports_overlaps 0 s.rows i j;
  quiet_fallbacks ONone 0 s.rows i j;
  quiet_prefixes 0 s.reserved i j;
  quiet_repeats 0 s.reserved i j;
  match nth s.rows i, nth s.rows j with
  | OSome r, OSome r' -> overlapping_is_collision r r'
  | _ -> ()

/// No two rows of a list overlap.
let rec apart (#a: Type0) (rows: list (row a)) : Tot bool (decreases rows) =
  match rows with
  | [] -> true
  | r :: rest -> count (overlapping r) rest = 0 && apart rest

let rec with_none (#a: Type0) (i: nat) (r: row a) (j: nat) (rest: list (row a))
  : Lemma (ensures overlaps_with i r j rest == [] <==> count (overlapping r) rest = 0) (decreases rest) =
  match rest with
  | [] -> ()
  | _ :: rest' -> with_none i r (j + 1) rest'

let rec overlaps_none (#a: Type0) (i: nat) (rows: list (row a))
  : Lemma (ensures overlaps i rows == [] <==> apart rows = true) (decreases rows) =
  match rows with
  | [] -> ()
  | r :: rest ->
    with_none i r (i + 1) rest;
    overlaps_none (i + 1) rest

let rec matched_alone (#a: Type0) (q: request) (r: row a) (rest: list (row a))
  : Lemma (requires count (overlapping r) rest = 0 /\ row_matches q r)
    (ensures count (row_matches q) rest = 0) (decreases rest) =
  match rest with
  | [] -> ()
  | r' :: rest' ->
    overlap_exact r r' q;
    matched_alone q r rest'

let rec apart_matches_once (#a: Type0) (q: request) (rows: list (row a))
  : Lemma (requires apart rows) (ensures count (row_matches q) rows <= 1) (decreases rows) =
  match rows with
  | [] -> ()
  | r :: rest ->
    if row_matches q r then matched_alone q r rest else apart_matches_once q rest

(* ---- the order of the rows ------------------------------------------------------------------------ *)

/// `l'` is `l` in another order.
noeq
type perm (a: Type0) : list a -> list a -> Type0 =
  | PermNil : perm a [] []
  | PermSkip : x: a -> l: list a -> l': list a -> perm a l l' -> perm a (x :: l) (x :: l')
  | PermSwap : x: a -> y: a -> l: list a -> perm a (x :: y :: l) (y :: x :: l)
  | PermTrans : l: list a -> m: list a -> n: list a -> perm a l m -> perm a m n -> perm a l n

let rec perm_count (#a: Type0) (p: (a -> Tot bool)) (l l': list a) (h: perm a l l')
  : Lemma (ensures count p l = count p l') (decreases h) =
  match h with
  | PermNil -> ()
  | PermSkip _ m m' h' -> perm_count p m m' h'
  | PermSwap x y m ->
    assert (count p (y :: m) = (if p y then 1 else 0) + count p m);
    assert (count p (x :: m) = (if p x then 1 else 0) + count p m)
  | PermTrans _ m _ h1 h2 ->
    perm_count p l m h1;
    perm_count p m l' h2

let rec none_first (#a: Type0) (p: (a -> Tot bool)) (l: list a)
  : Lemma (ensures count p l = 0 <==> ONone? (first p l)) (decreases l) =
  match l with
  | [] -> ()
  | _ :: rest -> none_first p rest

let rec perm_first (#a: Type0) (p: (a -> Tot bool)) (l l': list a) (h: perm a l l')
  : Lemma (requires count p l <= 1) (ensures first p l == first p l') (decreases h) =
  match h with
  | PermNil -> ()
  | PermSkip x m m' h' -> if p x then () else perm_first p m m' h'
  | PermSwap x y m ->
    assert (count p (y :: m) = (if p y then 1 else 0) + count p m);
    assert (first p (y :: m) == (if p y then OSome y else first p m));
    assert (first p (x :: m) == (if p x then OSome x else first p m))
  | PermTrans _ m _ h1 h2 ->
    perm_first p l m h1;
    perm_count p l m h1;
    perm_first p m l' h2

let overlapping_symmetric (#a: Type0) (r r': row a)
  : Lemma (overlapping r r' = overlapping r' r) =
  overlapping_is_collision r r';
  overlapping_is_collision r' r

let rec perm_apart (#a: Type0) (l l': list (row a)) (h: perm (row a) l l')
  : Lemma (requires apart l) (ensures apart l') (decreases h) =
  match h with
  | PermNil -> ()
  | PermSkip x m m' h' ->
    perm_count (overlapping x) m m' h';
    perm_apart m m' h'
  | PermSwap x y m ->
    overlapping_symmetric x y;
    assert (count (overlapping x) (y :: m) = (if overlapping x y then 1 else 0) + count (overlapping x) m);
    assert (count (overlapping y) (x :: m) = (if overlapping y x then 1 else 0) + count (overlapping y) m);
    assert (apart (y :: m) = (count (overlapping y) m = 0 && apart m));
    assert (apart (x :: m) = (count (overlapping x) m = 0 && apart m));
    assert (apart (x :: y :: m) = (count (overlapping x) (y :: m) = 0 && apart (y :: m)));
    assert (apart (y :: x :: m) = (count (overlapping y) (x :: m) = 0 && apart (x :: m)))
  | PermTrans _ m _ h1 h2 ->
    perm_apart l m h1;
    perm_apart m l' h2

/// A row refused on its own, whatever its position.
let refused_alone (#a: Type0) (raw: bool) (r: row a) : Tot bool = Cons? (row_refusals raw 0 r)

let refuse_pattern_empty (i: nat) (ds: list defect) : Lemma (refuse_pattern i ds == [] <==> ds == []) = ()

let alone_anywhere (#a: Type0) (raw: bool) (i: nat) (r: row a)
  : Lemma (row_refusals raw i r == [] <==> refused_alone raw r = false) =
  match matching_of r.kind with
  | OSome m ->
    refuse_pattern_empty i (pattern_defects m.path);
    refuse_pattern_empty 0 (pattern_defects m.path)
  | ONone -> ()

let rec each_row_none (#a: Type0) (raw: bool) (i: nat) (rows: list (row a))
  : Lemma (ensures each_row raw i rows == [] <==> count (refused_alone raw) rows = 0) (decreases rows) =
  match rows with
  | [] -> ()
  | r :: rest ->
    alone_anywhere raw i r;
    each_row_none raw (i + 1) rest

let rec fallbacks_none (#a: Type0) (seen: opt nat) (i: nat) (rows: list (row a))
  : Lemma
    (ensures second_fallbacks seen i rows == [] <==>
      count is_fallback rows + (if OSome? seen then 1 else 0) <= 1)
    (decreases rows) =
  match rows with
  | [] -> ()
  | r :: rest ->
    if is_fallback r then
      (match seen with
       | ONone -> fallbacks_none (OSome i) (i + 1) rest
       | OSome _ -> ())
    else fallbacks_none seen (i + 1) rest

/// What it is for a surface to be valid, with no position in it.
let valid_spec (#a: Type0) (raw: bool) (s: surface a)
  : Lemma
    (refusals raw s == [] <==>
      (count (refused_alone raw) s.rows = 0 /\ apart s.rows = true /\ count is_fallback s.rows <= 1 /\
        each_prefix 0 s.reserved == [] /\ repeated_prefixes 0 s.reserved == [])) =
  each_row_none raw 0 s.rows;
  overlaps_none 0 s.rows;
  fallbacks_none ONone 0 s.rows

/// **At most one row of a valid surface matches a request.** The count is over positions, so two equal rows
/// would count twice.
let at_most_one (#a: Type0) (raw: bool) (s: surface a) (q: request)
  : Lemma (requires refusals raw s == []) (ensures count (row_matches q) s.rows <= 1) =
  valid_spec raw s;
  apart_matches_once q s.rows

/// **One row or none, whatever the order of the rows.** In a valid surface at most one row matches a request;
/// and any permutation of the rows is itself valid and gives every request the same answer, the fallback's
/// included.
let one_row_or_none (#a: Type0) (raw: bool) (s s': surface a) (h: perm (row a) s.rows s'.rows) (q: request)
  : Lemma (requires refusals raw s == [] /\ s'.reserved == s.reserved)
    (ensures count (row_matches q) s.rows <= 1 /\ refusals raw s' == [] /\ find s' q == find s q) =
  at_most_one raw s q;
  valid_spec raw s;
  valid_spec raw s';
  perm_count (refused_alone raw) s.rows s'.rows h;
  perm_count is_fallback s.rows s'.rows h;
  perm_apart s.rows s'.rows h;
  perm_first (row_matches q) s.rows s'.rows h;
  perm_first is_fallback s.rows s'.rows h

/// Adding a row to a surface, where the result is valid, does not change the answer to a request another row
/// matched. With `one_row_or_none` this holds wherever the row is added.
let adding_a_row (#a: Type0) (raw: bool) (x: row a) (s: surface a) (q: request)
  : Lemma
    (requires refusals raw ({ rows = x :: s.rows; reserved = s.reserved }) == [] /\ count (row_matches q) s.rows > 0)
    (ensures find ({ rows = x :: s.rows; reserved = s.reserved }) q == find s q) =
  let s' = { rows = x :: s.rows; reserved = s.reserved } in
  at_most_one raw s' q;
  assert (count (row_matches q) s'.rows = (if row_matches q x then 1 else 0) + count (row_matches q) s.rows);
  none_first (row_matches q) s.rows

let rec first_spec (#a: Type0) (p: (a -> Tot bool)) (l: list a)
  : Lemma
    (ensures (match first p l with
      | OSome x -> p x = true /\ (exists (i: nat). nth l i == OSome x)
      | ONone -> count p l = 0))
    (decreases l) =
  match l with
  | [] -> ()
  | x :: rest ->
    if p x then assert (nth l 0 == OSome x)
    else begin
      first_spec p rest;
      introduce forall (i: nat) (y: a). nth rest i == OSome y ==> nth l (i + 1) == OSome y
      with ()
    end

/// **What a request is answered with, exactly, for any surface.** A row that matches it; or the fallback, and
/// then no row matches, the method is GET, and the path is a path outside every reserved prefix; or none, and
/// then no row matches and the surface has no fallback or the fallback may not answer.
let fallback_answers_last (#a: Type0) (s: surface a) (q: request)
  : Lemma
    (match find s q with
     | OSome r ->
       (exists (i: nat). nth s.rows i == OSome r) /\
       ((row_matches q r /\ ~(is_fallback r)) \/
         (is_fallback r /\ count (row_matches q) s.rows = 0 /\ fallback_may_answer s.reserved q))
     | ONone ->
       count (row_matches q) s.rows = 0 /\
       (count is_fallback s.rows = 0 \/ ~(fallback_may_answer s.reserved q))) =
  first_spec (row_matches q) s.rows;
  first_spec is_fallback s.rows;
  none_first (row_matches q) s.rows

(* ---- the text form -------------------------------------------------------------------------------- *)

let opens_doubled (s: text) : Tot bool =
  match s with
  | c :: _ -> c = 123
  | [] -> false

#push-options "--fuel 3 --ifuel 2"
let rec scan_written (t: text) : Lemma (ensures scan_literal (escape t) == NEnd t) (decreases t) =
  match t with
  | [] -> ()
  | _ :: rest -> scan_written rest

let rec scan_written_open (t rest: text)
  : Lemma (requires not (opens_doubled rest))
    (ensures scan_literal (append (escape t) (123 :: rest)) == NOpen t rest) (decreases t) =
  match t with
  | [] -> ()
  | _ :: t' -> scan_written_open t' rest

let rec scan_inverse (s: text)
  : Lemma
    (ensures (match scan_literal s with
      | NEnd l -> s == escape l
      | NOpen l r -> s == append (escape l) (123 :: r)
      | NBad -> True))
    (decreases s) =
  match s with
  | [] -> ()
  | 123 :: 123 :: rest -> scan_inverse rest
  | 123 :: _ -> ()
  | 125 :: 125 :: rest -> scan_inverse rest
  | 125 :: _ -> ()
  | _ :: rest -> scan_inverse rest
#pop-options

let rec lacks (c: int) (s: text) : Tot bool (decreases s) =
  match s with
  | [] -> true
  | x :: rest -> x <> c && lacks c rest

let rec cut_written (c: int) (l r: text)
  : Lemma (requires lacks c l) (ensures cut_at c (append l (c :: r)) == Cut l r) (decreases l) =
  match l with
  | [] -> ()
  | _ :: rest -> cut_written c rest r

let rec cut_inverse (c: int) (s: text)
  : Lemma (ensures (match cut_at c s with | Cut l r -> s == append l (c :: r) | NoCut -> True)) (decreases s) =
  match s with
  | [] -> ()
  | _ :: rest -> cut_inverse c rest

let rec append_assoc (a b c: text)
  : Lemma (ensures append (append a b) c == append a (append b c)) (decreases a) =
  match a with
  | [] -> ()
  | _ :: rest -> append_assoc rest b c

let rec lacks_append (c: int) (a b: text)
  : Lemma (ensures lacks c (append a b) = (lacks c a && lacks c b)) (decreases a) =
  match a with
  | [] -> ()
  | _ :: rest -> lacks_append c rest b

let rec name_rest_lacks (s: text)
  : Lemma (requires name_rest s) (ensures lacks 58 s /\ lacks 125 s /\ path_units s) (decreases s) =
  match s with
  | [] -> ()
  | _ :: rest -> name_rest_lacks rest

/// A segment whose capture, if it has one, is well named.
let named (g: segment) : Tot bool =
  match name_of g with
  | OSome n -> name_ok n
  | ONone -> true

#push-options "--fuel 2 --ifuel 2"
let capture_text_spec (k: capture)
  : Lemma (read_capture (capture_text k) == OSome k /\ lacks 125 (capture_text k) /\ path_units (capture_text k)) =
  match k with
  | CText -> assert_norm (read_capture (capture_text CText) == OSome CText /\ lacks 125 (capture_text CText) /\ path_units (capture_text CText))
  | CInteger ->
    assert_norm (read_capture (capture_text CInteger) == OSome CInteger /\ lacks 125 (capture_text CInteger) /\ path_units (capture_text CInteger))
  | CIdentifier ->
    assert_norm (read_capture (capture_text CIdentifier) == OSome CIdentifier /\ lacks 125 (capture_text CIdentifier) /\ path_units (capture_text CIdentifier))

let segment_read_written (k: nat) (g: segment)
  : Lemma (requires named g) (ensures read_segment k (write_segment g) == GRead g) =
  match g with
  | SLiteral t -> scan_written t
  | STrailing n ->
    name_rest_lacks (Cons?.tl n);
    let body = 42 :: n in
    cut_written 125 body [];
    assert (scan_literal (write_segment g) == NOpen [] (append body [125]))
  | SCapture before n c after ->
    name_rest_lacks (Cons?.tl n);
    capture_text_spec c;
    let body = append n (58 :: capture_text c) in
    let opened = append n (58 :: append (capture_text c) (125 :: escape after)) in
    append_assoc n (58 :: capture_text c) (125 :: escape after);
    assert (append (58 :: capture_text c) (125 :: escape after) ==
      58 :: append (capture_text c) (125 :: escape after));
    lacks_append 125 n (58 :: capture_text c);
    cut_written 125 body (escape after);
    scan_written_open before opened;
    scan_written after;
    cut_written 58 n (capture_text c)

let segment_write_read (k: nat) (s: text)
  : Lemma (match read_segment k s with | GRead g -> write_segment g == s | GNot _ -> True) =
  scan_inverse s;
  match scan_literal s with
  | NOpen before opened ->
    cut_inverse 125 opened;
    (match cut_at 125 opened with
     | Cut body tail ->
       scan_inverse tail;
       (match scan_literal tail with
        | NEnd after ->
          (match body with
           | 42 :: n -> ()
           | _ ->
             cut_inverse 58 body;
             (match cut_at 58 body with
              | Cut n c ->
                (match read_capture c with
                 | OSome k' ->
                   append_assoc n (58 :: c) (125 :: escape after);
                   assert (append (58 :: c) (125 :: escape after) == 58 :: append c (125 :: escape after))
                 | ONone -> ())
              | NoCut -> ()))
        | _ -> ())
     | NoCut -> ())
  | _ -> ()
#pop-options

let rec written (p: pattern) : Tot (list text) (decreases p) =
  match p with
  | [] -> []
  | g :: rest -> write_segment g :: written rest

let rec write_is_path (p: pattern) : Lemma (ensures write p == path_of (written p)) (decreases p) =
  match p with
  | [] -> ()
  | _ :: rest -> write_is_path rest

let rec all_named (p: pattern) : Tot bool (decreases p) =
  match p with
  | [] -> true
  | g :: rest -> named g && all_named rest

let rec names_named (k: nat) (seen: list text) (p: pattern)
  : Lemma (requires name_defects k seen p == []) (ensures all_named p) (decreases p) =
  match p with
  | [] -> ()
  | g :: rest ->
    (match name_of g with
     | ONone -> names_named (k + 1) seen rest
     | OSome n -> names_named (k + 1) (n :: seen) rest)

#push-options "--fuel 3 --ifuel 2"
let rec units_escape (t: text) : Lemma (ensures path_units (escape t) = path_units t) (decreases t) =
  match t with
  | [] -> ()
  | _ :: rest -> units_escape rest

let units_written_segment (g: segment)
  : Lemma (requires named g /\ literal_units g) (ensures path_units (write_segment g)) =
  match g with
  | SLiteral t -> units_escape t
  | STrailing n ->
    name_rest_lacks (Cons?.tl n);
    units_append n [125]
  | SCapture before n c after ->
    units_escape before;
    units_escape after;
    name_rest_lacks (Cons?.tl n);
    capture_text_spec c;
    let closing = 125 :: escape after in
    assert (path_units closing);
    let reads = 58 :: append (capture_text c) closing in
    units_append (capture_text c) closing;
    assert (path_units reads);
    assert (path_units n);
    let opened = 123 :: append n reads in
    units_append n reads;
    assert (path_units opened);
    units_append (escape before) opened
#pop-options

#push-options "--fuel 3 --ifuel 2"
let rec units_written (k: nat) (p: pattern)
  : Lemma (requires all_named p /\ shape_defects k p == []) (ensures all_units (written p)) (decreases p) =
  match p with
  | [] -> ()
  | g :: rest ->
    units_written_segment g;
    (match g with
     | STrailing _ -> ()
     | _ -> units_written (k + 1) rest)
#pop-options

let rec segments_read_written (k: nat) (p: pattern)
  : Lemma (requires all_named p) (ensures read_segments k (written p) == Read p) (decreases p) =
  match p with
  | [] -> ()
  | g :: rest ->
    segment_read_written k g;
    segments_read_written (k + 1) rest

let rec segments_write_read (k: nat) (ss: list text)
  : Lemma (ensures (match read_segments k ss with | Read p -> written p == ss | NotRead _ -> True))
    (decreases ss) =
  match ss with
  | [] -> ()
  | s :: rest ->
    segment_write_read k s;
    segments_write_read (k + 1) rest

#push-options "--fuel 2 --ifuel 2"
let rec split_joined (s: text) : Lemma (ensures path_of (split s) == 47 :: s) (decreases s) =
  match s with
  | [] -> ()
  | _ :: rest -> split_joined rest
#pop-options

/// **What is written is read back:** for every pattern validation finds nothing wrong with, the reader takes
/// the written form to that pattern.
let read_write (p: pattern)
  : Lemma (requires pattern_defects p == []) (ensures read (write p) == Read p) =
  names_named 0 [] p;
  units_written 0 p;
  write_is_path p;
  match written p with
  | s :: rest ->
    split_join s rest;
    segments_read_written 0 p
  | [] -> ()

/// **What is read was written:** every text the reader accepts is the written form of its pattern, and that
/// pattern has no defect. So a pattern has one spelling.
let write_read (s: text)
  : Lemma (match read s with | Read p -> write p == s /\ pattern_defects p == [] | NotRead _ -> True) =
  match s with
  | 47 :: rest ->
    segments_write_read 0 (split rest);
    split_joined rest;
    (match read_segments 0 (split rest) with
     | Read p -> write_is_path p
     | NotRead _ -> ())
  | _ -> ()
