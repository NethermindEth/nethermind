-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Extracted
import Nethermind.Evm.Precompiles.Bls12381.Gates.Carry.Steps

namespace Bls12381Proof.Carry

/-- `Bls12381Affine.Carry` meets `carryContract`. -/
theorem correctness : carryContract.Holds Extracted.program carryIndex := holds
#print axioms correctness

end Bls12381Proof.Carry
