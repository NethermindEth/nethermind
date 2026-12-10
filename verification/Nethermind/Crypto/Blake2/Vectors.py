"""Generates Vectors.lean: BLAKE2F inputs with their expected results, checked against EthLib's
EIP-152 specification by `#guard`.

Sources, both from one ethereum/execution-specs commit:
- every input of `tests/istanbul/eip152_blake2/test_blake2.py` (the EIP-152 vectors and the EEST
  cases), with the result the test expects;
- random and edge inputs, with the result of EELS's `ethereum.crypto.blake2` and the order of checks
  of its `blake2f` precompile (length, then gas, then the flag).

Usage: python3 Vectors.py <execution-specs checkout> <commit>
Needs Python 3.10+ and the `ethereum-types` package (EELS's `blake2.py` imports it).
"""
import importlib.util
import json
import pathlib
import random
import subprocess
import sys
import tempfile
import types

repo, commit = pathlib.Path(sys.argv[1]), sys.argv[2]


def show(path):
    return subprocess.check_output(["git", "-C", str(repo), "show", f"{commit}:{path}"])


scratch = tempfile.TemporaryDirectory()
eest_dir = pathlib.Path(scratch.name) / "eip152_blake2"
eest_dir.mkdir()
for name in ["spec", "common", "test_blake2"]:
    (eest_dir / f"{name}.py").write_bytes(show(f"tests/istanbul/eip152_blake2/{name}.py"))


# --- EEST: run the test module's parameter lists with the framework stubbed out. ---

class Bytes(bytes):
    def __new__(cls, value=b""):
        if isinstance(value, str):
            value = bytes.fromhex(value.removeprefix("0x"))
        return super().__new__(cls, value)


class TestParameterGroup:
    def __init__(self, **fields):
        for name, value in fields.items():
            setattr(self, name, value)
        if type(self).__name__ == "Blake2bInput":
            for name in ("h", "m", "t_0", "t_1"):
                if isinstance(getattr(self, name), str):
                    setattr(self, name, Bytes(getattr(self, name)))


class Anything:
    def __getattr__(self, name):
        return Anything()

    def __call__(self, *args, **kwargs):
        return args[0] if len(args) == 1 and callable(args[0]) and not kwargs else Anything()

    def __getitem__(self, key):
        return Anything()


params = []


class Param:
    def __init__(self, *values, id=None, marks=None):
        self.values, self.id = values, id


def parametrize(names, values, **kwargs):
    """Collect `data` (the call fails) and `data, output` (it returns `output`) parameters."""
    if list(names) in (["data"], ["data", "output"]):
        params.extend(values)
    return lambda f: f


def stub(name, **attributes):
    module = types.ModuleType(name)
    module.__getattr__ = lambda attribute: Anything()
    for key, value in attributes.items():
        setattr(module, key, value)
    sys.modules[name] = module


mark = Anything()
mark.parametrize = parametrize
stub("pytest", param=Param, mark=mark)
stub("execution_testing", Bytes=Bytes, TestParameterGroup=TestParameterGroup)
package = types.ModuleType("blake2_tests")
package.__path__ = [str(eest_dir)]
sys.modules["blake2_tests"] = package


def load(name):
    spec = importlib.util.spec_from_file_location(f"blake2_tests.{name}", eest_dir / f"{name}.py")
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)


for name in ["spec", "common", "test_blake2"]:
    load(name)

rows, seen = [], set()


def add(source, name, data, outcome):
    if (data, outcome) not in seen:
        seen.add((data, outcome))
        rows.append((source, name, data, outcome))


def eest_outcome(data, expected):
    if expected is not None:
        return ("ok", "".join(part.removeprefix("0x").rjust(64, "0")
                              for part in (expected.data_1, expected.data_2)))
    if len(data) == 213 and data[212] in (0, 1):
        return ("outOfGas", None)  # the call runs out of gas; its input is well formed
    return ("rejected", None)


for param in params:
    data, expected = (param.values + (None,))[:2]
    data = Bytes(data) if isinstance(data, str) else bytes(data)
    add("EEST", param.id, data, eest_outcome(data, expected))

# --- EELS: random and edge inputs. ---

if True:  # EELS, beside the copied tests
    root = scratch.name
    crypto = pathlib.Path(root) / "ethereum" / "crypto"
    crypto.mkdir(parents=True)
    (crypto.parent / "__init__.py").write_text("")
    (crypto / "__init__.py").write_text("")
    (crypto / "blake2.py").write_bytes(show("src/ethereum/crypto/blake2.py"))
    sys.path.insert(0, root)
    from ethereum.crypto.blake2 import Blake2b

    def eels(data):
        if len(data) != 213:
            return ("rejected", None)
        blake2b = Blake2b()
        rounds, h, m, t_0, t_1, f = blake2b.get_blake2_parameters(data)
        if f not in [0, 1]:
            return ("rejected", None)
        return ("ok", bytes(blake2b.compress(rounds, h, m, t_0, t_1, f)).hex())

    rng = random.Random(152)
    for n in range(40):
        rounds = rng.choice([0, 1, 2, 9, 10, 11, 12, 19, 20, 21, rng.randrange(0, 64)])
        body = bytes(rng.getrandbits(8) for _ in range(208))
        flag = rng.choice([0, 1, 0, 1, 2, 0xFF, 0x80])
        data = rounds.to_bytes(4, "big") + body + bytes([flag])
        add("EELS", f"random-{n}", data, eels(data))
    for length in [0, 1, 4, 212, 214, 300]:
        data = bytes(rng.getrandbits(8) for _ in range(length))
        add("EELS", f"length-{length}", data, eels(data))
    for name, fill, flag in [("all-ones", 0xFF, 1), ("all-zero", 0, 0)]:
        data = (12).to_bytes(4, "big") + bytes([fill]) * 208 + bytes([flag])
        add("EELS", name, data, eels(data))

lines = [
    "import EthLib.Execution.Evm.Precompiles.Blake2f",
    "",
    f"/-! Generated by `Vectors.py`; do not edit. {len(rows)} BLAKE2F inputs checked against EthLib's",
    f"    EIP-152 specification, from ethereum/execution-specs `{commit}`:",
    "    - `tests/istanbul/eip152_blake2/test_blake2.py`: the EIP-152 vectors and the EEST cases;",
    "    - random and edge inputs, with the result of EELS's `ethereum.crypto.blake2` in the order of",
    "      checks of its `blake2f` precompile. -/",
    "",
    "namespace Blake2Proof.Vectors",
    "open EthLib.Execution.Evm.Precompiles.Blake2f",
    "open EthLib.Base (hexBytes? hexString)",
    "",
    "/-- The input bytes; `none` for a malformed literal, which then fails every guard. -/",
    "def bytes? (digits : String) : Option ByteArray := hexBytes? digits.toList",
    "",
    "/-- The output as hex, or `some none` when the input is rejected. -/",
    "def result (digits : String) : Option (Option String) :=",
    "  (bytes? digits).map fun data =>",
    "    match output data with",
    "    | .ok out => some (hexString out.toList)",
    "    | .error _ => none",
    "",
    "def gas (digits : String) : Option Nat := (bytes? digits).map gasCost",
    "",
    "/-- One gas short of the price fails for lack of gas, before F runs. -/",
    "def outOfGas (digits : String) : Bool :=",
    "  (bytes? digits).any fun data =>",
    "    0 < gasCost data &&",
    "      match blake2f data (gasCost data - 1) with",
    "      | .error (.outOfGas ..) => true",
    "      | _ => false",
    "",
]
for source, name, data, (kind, output) in rows:
    lines.append(f"-- {source}: {name}")
    if kind == "ok":
        rounds = int.from_bytes(data[:4], "big")
        lines.append(f'#guard result "{data.hex()}" == some (some "0x{output}")')
        lines.append(f'#guard gas "{data.hex()}" == some {rounds}')
    elif kind == "outOfGas":
        lines.append(f'#guard outOfGas "{data.hex()}"')
    else:
        lines.append(f'#guard result "{data.hex()}" == some none')
lines += ["", "end Blake2Proof.Vectors", ""]
(pathlib.Path(__file__).parent / "Vectors.lean").write_text("\n".join(lines))
print(f"{len(rows)} vectors")
