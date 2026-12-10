module

public import EthLib.Cryptography.Bls.Fp
public import EthLib.Cryptography.Bls.Fr
public import EthLib.Cryptography.ScalarProduct

/-!
# `G1`

The curve `E : y^2 = x^3 + 4` over `Fp`.

A point is a Jacobian triple `(X, Y, Z)`, for the affine point `(X / Z^2, Y / Z^3)`.

A triple `(X, Y, 0)` is the point at infinity.

Affine addition needs one inversion, which costs about `log p` multiplications.

Jacobian doubling and addition need none, and one inversion at the end gives the affine form.

The formulas are those of the explicit-formulas database, for short Weierstrass curves with `a = 0`:
<https://hyperelliptic.org/EFD/g1p/auto-shortw-jacobian-0.html>

No formula reads the constant `4`, so they hold on every curve `y^2 = x^3 + b`, for inputs on it.

The code reads only the field operations of its base field.

So `G2` runs the same code over `Fp2`, and proofs can run it over another field.
-/

@[expose] public section

namespace EthLib.Cryptography.Bls

/-- A point in Jacobian projective coordinates: a point of `G1` over `Fp`, of `G2` over `Fp2`.

`z = 0` is the point at infinity.

The base field is `Fp` unless stated. -/
structure G1 (F : Type := Fp) where
  x : F
  y : F
  z : F
deriving Inhabited, BEq, Repr

namespace G1

section BaseField

variable {F : Type} [BaseField F]

/-- The x-coordinate of the generator of G1, as an integer. -/
def generatorX : Nat :=
  0x17f1d3a73197d7942695638c4fa9ac0fc3688c4f9774b905a14e3a3f171bac586c55e83ff97a1aeffb3af00adb22c6bb

/-- The y-coordinate of the generator of G1, as an integer. -/
def generatorY : Nat :=
  0x08b3f481e3aaa0f1a09e30ed741d8ae4fcf5e095d5d00af600db18cb2c04b3edd03cc744a2888ae40caa232946c5e7e1

/-- Affine generator of G1, embedded with `z = 1`. -/
def generator : G1 F := ⟨BaseField.ofNat generatorX, BaseField.ofNat generatorY, BaseField.one⟩

end BaseField

variable {F : Type} [FieldOps F]

/-- The point at infinity. -/
def zero : G1 F := ⟨FieldOps.one, FieldOps.one, FieldOps.zero⟩

@[inline] def isInfinity (p : G1 F) : Bool := FieldOps.isZero p.z

/-- Jacobian point doubling for `a = 0` curves, from `A = X1^2`, `B = Y1^2` and `E = 3*A`.

These are the `dbl-2009-l` formulas of the explicit-formulas database, for a finite point.

Other values of `A`, `B` and `E` give no meaningful point, and the point at infinity is not tested.

Each product by 2 or 8 is written as additions, which are cheaper than a multiplication. -/
def doubleOf (p : G1 F) (A B E : F) : G1 F :=
  -- dbl-2009-l: `C = B^2`.
  let C := FieldOps.square B
  -- `D = 2*((X1+B)^2-A-C)`.
  let t := FieldOps.square (p.x + B) - A - C
  let D := t + t
  -- `F = E^2`.
  let F := FieldOps.square E
  -- `X3 = F-2*D`.
  let x' := F - (D + D)
  -- `Y3 = E*(D-X3)-8*C`, with `8*C` as three doublings.
  let C2 := C + C
  let C4 := C2 + C2
  let y' := E * (D - x') - (C4 + C4)
  -- `Z3 = 2*Y1*Z1`.
  let z' := (p.y + p.y) * p.z
  ⟨x', y', z'⟩

/-- Jacobian point doubling for `a = 0` curves.

At infinity it returns the point, else the doubling above from the squares of `X1` and `Y1`. -/
def double (p : G1 F) : G1 F :=
  -- At infinity `Z3 = 2*Y1*Z1` is 0 anyway, so the point is returned without the work.
  if FieldOps.isZero p.z then p else
    -- dbl-2009-l: `A = X1^2`, `B = Y1^2`, `E = 3*A`, with the product by 3 as two additions.
    let A := FieldOps.square p.x
    doubleOf p A (FieldOps.square p.y) (A + A + A)

/-- Negation: `(x, y, z) ↦ (x, −y, z)`. -/
@[inline] def neg (p : G1 F) : G1 F := ⟨p.x, -p.y, p.z⟩

/-- `p + q` for two finite points, by the `add-2007-bl` formulas of the explicit-formulas database.

Each product by 2 is written as an addition.

Equal points double, and opposite points sum to the point at infinity. -/
def addGeneral (p q : G1 F) : G1 F :=
  -- add-2007-bl: `Z1Z1 = Z1^2`, `Z2Z2 = Z2^2`, `U1 = X1*Z2Z2`, `U2 = X2*Z1Z1`.
  let z1z1 := FieldOps.square p.z
  let z2z2 := FieldOps.square q.z
  let u1 := p.x * z2z2
  let u2 := q.x * z1z1
  -- `S1 = Y1*Z2*Z2Z2`, `S2 = Y2*Z1*Z1Z1`.
  let s1 := p.y * q.z * z2z2
  let s2 := q.y * p.z * z1z1
  -- `H = 0` when `U1 = U2`, and the formulas then give the point at infinity even for equal points.
  --
  -- So equal points double, and opposite points give the point at infinity.
  if FieldOps.beq u1 u2 then
    if FieldOps.beq s1 s2 then double p else zero
  else
    -- `H = U2-U1`, `I = (2*H)^2`, `J = H*I`.
    let h := u2 - u1
    let h2 := h + h
    let i := FieldOps.square h2
    let j := h * i
    -- `r = 2*(S2-S1)`, `V = U1*I`.
    let r := (s2 - s1) + (s2 - s1)
    let v := u1 * i
    -- `X3 = r^2-J-2*V`.
    let x' := FieldOps.square r - j - (v + v)
    -- `Y3 = r*(V-X3)-2*S1*J`.
    let y' := r * (v - x') - (s1 + s1) * j
    -- `Z3 = ((Z1+Z2)^2-Z1Z1-Z2Z2)*H`.
    let z' := (FieldOps.square (p.z + q.z) - z1z1 - z2z2) * h
    ⟨x', y', z'⟩

/-- `p + q` for finite points where `q` has `z = 1`, by the `madd-2007-bl` formulas.

These are the general formulas with `z2 = 1`, so `u1 = x1` and `s1 = y1`.

The last coordinate `((z1 + 1)^2 - z1^2 - 1) * h` simplifies to `2 * z1 * h`.

They take 11 multiplications instead of 16, and give the same coordinates. -/
def addMixed (p q : G1 F) : G1 F :=
  -- madd-2007-bl: `Z1Z1 = Z1^2`, `U2 = X2*Z1Z1`, `S2 = Y2*Z1*Z1Z1`.
  let z1z1 := FieldOps.square p.z
  let u2 := q.x * z1z1
  let s2 := q.y * p.z * z1z1
  -- `H = 0` when `U2 = X1`, and the formulas then give the point at infinity even for equal points.
  --
  -- So equal points double, and opposite points give the point at infinity.
  if FieldOps.beq p.x u2 then
    if FieldOps.beq p.y s2 then double p else zero
  else
    -- `H = U2-X1`, `I = 4*HH` computed as `(2*H)^2` without `HH`, and `J = H*I`.
    let h := u2 - p.x
    let h2 := h + h
    let i := FieldOps.square h2
    let j := h * i
    -- `r = 2*(S2-Y1)`, `V = X1*I`.
    let r := (s2 - p.y) + (s2 - p.y)
    let v := p.x * i
    -- `X3 = r^2-J-2*V`.
    let x' := FieldOps.square r - j - (v + v)
    -- `Y3 = r*(V-X3)-2*Y1*J`.
    let y' := r * (v - x') - (p.y + p.y) * j
    -- `Z3 = (Z1+H)^2-Z1Z1-HH`, which is `2*Z1*H`, computed as such.
    let z' := (p.z + p.z) * h
    ⟨x', y', z'⟩

/-- Jacobian addition. Handles all special cases (infinity, doubling, opposite-sign points).

Every point decompressed from bytes has `z = 1`, and then the mixed formulas apply.

So most additions in a multi-scalar multiplication take that shorter path. -/
def add (p q : G1 F) : G1 F :=
  if FieldOps.isZero p.z then q else
  if FieldOps.isZero q.z then p else
  if FieldOps.beq q.z FieldOps.one then addMixed p q else addGeneral p q

instance : Add (G1 F) := ⟨add⟩
instance : Neg (G1 F) := ⟨neg⟩

/-- Project a Jacobian point to affine `(x, y)`. Undefined at infinity. -/
def toAffine (p : G1 F) : F × F :=
  if FieldOps.isZero p.z then (FieldOps.zero, FieldOps.zero)
  else
    let zinv  := FieldOps.inverse p.z
    let zinv2 := zinv * zinv
    let zinv3 := zinv2 * zinv
    (p.x * zinv2, p.y * zinv3)

/-- Scalar multiplication, left to right on the non-adjacent form of `k`.

Each addition adds `p` or `-p`, so it takes the shorter mixed formulas when `p` has `z = 1`. -/
@[specialize] def mulNat (p : G1 F) (k : Nat) : G1 F :=
  ScalarProduct.naf double add zero p (neg p) k

@[inline] def mul (p : G1 F) (s : Fr) : G1 F := mulNat p s.val

/-- `[k] p + [l] q`, with one chain of doublings for both products. -/
@[specialize] def mulAdd (p : G1 F) (k : Fr) (q : G1 F) (l : Fr) : G1 F :=
  ScalarProduct.joint double add zero p (neg p) q (neg q) k.val l.val

/-- `[r] p`, computed as `[t^2] ([t^2] p - p) + p`, since `r = t^4 - t^2 + 1`.

Here `t` is the BLS parameter, and `|t|` has 64 bits, six of them set.

So the four products by `|t|` take at most 256 doublings and 24 additions.

One product by `r` would take at most 255 doublings and 60 additions. -/
def mulModulus (p : G1 F) : G1 F :=
  let a := mulNat (mulNat p blsX) blsX
  add (mulNat (mulNat (add a (neg p)) blsX) blsX) p

section BaseField

variable {F : Type} [BaseField F]

/-- A cube root of unity in the base field, other than `1`.

Of the two such roots, it is the one for which the map below acts as `[-t^2]` on `G1`. -/
def beta : F :=
  BaseField.ofNat
    0x5f19672fdf76ce51ba69c6076a0f77eaddb3a93be6f89688de17d813620a00022e01fffffffefffe

/-- The endomorphism `(x, y) ↦ (β x, y)` of the curve.

It keeps a point on `y^2 = x^3 + 4`, since `β^3 = 1`.

In Jacobian coordinates it scales `X` alone, since `x = X / Z^2`. -/
@[inline] def sigma (p : G1 F) : G1 F := ⟨beta * p.x, p.y, p.z⟩

end BaseField

/-- Whether two Jacobian triples denote the same point.

Two finite triples agree when `X1 Z2^2 = X2 Z1^2` and `Y1 Z2^3 = Y2 Z1^3`.

Two triples at infinity agree, and a finite triple never agrees with one at infinity. -/
def projectiveEq (p q : G1 F) : Bool :=
  if FieldOps.isZero p.z then FieldOps.isZero q.z
  else if FieldOps.isZero q.z then false
  else
    FieldOps.beq (p.x * (q.z * q.z)) (q.x * (p.z * p.z)) &&
    FieldOps.beq (p.y * ((q.z * q.z) * q.z)) (q.y * ((p.z * p.z) * p.z))

/-! ## Multi-scalar multiplication

Pippenger's algorithm splits each scalar into 8-bit windows.

- Window `k` sums `v * B_v`, where `B_v` is the sum of the points whose digit `k` is `v`.
- The windows combine as `acc = 2^8 * acc + S_k`, from the top window down.

Each window's sum needs only the points and the scalars, so each one runs as its own task.
-/

/-- Window `k` of the value of a scalar: its bits `[8k, 8k + 8)`. -/
def windowVal (s : Nat) (k : Nat) : Nat := (s >>> (k * 8)) &&& (1 <<< 8 - 1)

/-- A window of a scalar is a digit below `2^8`. -/
theorem windowVal_lt (s k : Nat) : windowVal s k < 256 :=
  Nat.lt_of_le_of_lt Nat.and_le_right (by decide)

/-- The first `nW` windows of the value of a scalar, as digits below `2^8`. -/
def msmDigits (nW s : Nat) : Vector (Fin 256) nW :=
  Vector.ofFn fun k => ⟨windowVal s k.val, windowVal_lt s k.val⟩

/-- The largest bit length among the values of the scalars.

Windows above it are all zero, so they are skipped. -/
def msmMaxBits {n : Nat} (vals : Vector Nat n) : Nat :=
  (List.finRange n).foldl (fun m j =>
    if vals[j.val] ≠ 0 then
      if vals[j.val].log2 + 1 > m then vals[j.val].log2 + 1 else m
    else m) 0

/-- The buckets of window `k`: bucket `v` sums the points whose digit `k` is `v`.

Bucket 0 stays empty, since those points contribute nothing. -/
def msmBuckets {n nW : Nat} (points : Vector (G1 F) n) (digits : Vector (Vector (Fin 256) nW) n)
    (k : Fin nW) : Vector (G1 F) 256 :=
  (List.finRange n).foldl (fun bs j =>
    let d : Fin 256 := digits[j.val][k.val]
    if d.val ≠ 0 then bs.set d.val (add bs[d.val] points[j.val]) else bs)
    (Vector.replicate 256 zero)

/-- `sum_v v * B_v`, by the running-sum trick, walking `v` from 255 down to 1.

The state is `(partialSum, running)`.

The running sum holds `sum_{u >= v} B_u`.

Adding it at each step counts bucket `u` exactly `u` times. -/
def msmRunning (bs : Vector (G1 F) 256) : MProd (G1 F) (G1 F) :=
  (List.finRange 255).foldl (fun rp vv =>
    let b := bs[255 - vv.val]
    ⟨add rp.1 (add rp.2 b), add rp.2 b⟩) ⟨zero, zero⟩

/-- One step of the window fold: shift `acc` up by 8 bits, then add the window sum `S`.

The first step starts from zero and skips the doublings. -/
def msmCombine (nW : Nat) (acc : G1 F) (kk : Nat) (S : G1 F) : G1 F :=
  if nW - 1 - kk + 1 < nW then
    add ((List.range' 0 8).foldl (fun a _ => double a) acc) S
  else
    add acc S

/-- Multi-scalar multiplication `sum_j [scalars[j]] points[j]`, by Pippenger's algorithm.

It reads the first `n` points and scalars, for `n` the smaller of the two sizes.

The window sums are independent, so each runs as its own task.

The fold then combines them in order, from the top window down. -/
def msm (points : Array (G1 F)) (scalars : Array Fr) : G1 F :=
  let n := min points.size scalars.size
  let pts : Vector (G1 F) n :=
    Vector.ofFn fun j => points[j.val]'(Nat.lt_of_lt_of_le j.isLt (Nat.min_le_left _ _))
  -- Leaving Montgomery form costs a product, so each scalar is converted once, before the windows.
  let vals : Vector Nat n :=
    Vector.ofFn fun j => (scalars[j.val]'(Nat.lt_of_lt_of_le j.isLt (Nat.min_le_right _ _))).val
  if n = 0 then zero
  else if msmMaxBits vals = 0 then zero
  else
    let nW := (msmMaxBits vals + 8 - 1) / 8
    -- Each scalar is split into its windows once, for all the windows.
    let digits := vals.map (msmDigits nW)
    let windows := List.finRange nW
    -- The windows are spawned from a task of their own.
    -- Lean's pool starts a new worker only when no worker is idle.
    -- From outside the pool, a burst of windows can all land on one idle worker.
    -- From a busy worker, each window finds no idle worker, and the pool grows.
    (Task.spawn fun _ =>
      -- Spawn every window first, then wait for them in fold order, from window `nW - 1` down.
      let sums := windows.map fun kk => Task.spawn fun _ =>
        (msmRunning (msmBuckets pts digits kk.rev)).1
      (windows.zip sums).foldl (fun acc w => msmCombine nW acc w.1.val w.2.get) zero).get

end G1

end EthLib.Cryptography.Bls
