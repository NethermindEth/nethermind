namespace Nethermind.PQ.Ethereum.LeanVm;

/// <summary>Ring switching: the 64 slice claims a Keccak reduction leaves become one claim on the committed column
/// (<c>ring_switch.rs</c>; <c>formal/Statement/Verifier/RingSwitch.lean</c>).</summary>
internal static class RingSwitch
{
    /// <summary>Phi's challenges come in two rows of this many: f_p then g_b.</summary>
    private const int MapWidth = 8;

    /// <summary><c>value^(2^(8 p))</c>.</summary>
    private static E Frobenius8(E value, int p)
    {
        for (int i = 0; i < MapWidth * p; i++) value = value.Square();
        return value;
    }

    /// <summary>The inner stage <c>Psi(v) = sum_b g_b v^(2^b)</c>.</summary>
    private static E Psi(E value, ReadOnlySpan<E> g)
    {
        E psi = E.Zero;
        E power = value;
        foreach (E gB in g)
        {
            psi += gB * power;
            power = power.Square();
        }
        return psi;
    }

    /// <summary><c>T = sum_i x^i Phi(s_i) = sum_p f_p (sum_i z_p^i Psi(s_i))^(2^(8p))</c>, <c>z_p = x^(2^(64 - 8p))</c>.</summary>
    private static E Target(ReadOnlySpan<E> s, ReadOnlySpan<E> f, ReadOnlySpan<E> g)
    {
        E[] images = new E[s.Length];
        for (int i = 0; i < s.Length; i++) images[i] = Psi(s[i], g);
        E target = E.Zero;
        E z = E.Gen;
        for (int p = MapWidth - 1; p >= 0; p--)
        {
            z = Frobenius8(z, 1);
            target += f[p] * Frobenius8(Multilinear.PolyEval(images, z), p);
        }
        return target;
    }

    /// <summary>The same map as a Frobenius sum, <c>Phi(v) = sum_k c_k v^(2^k)</c>: <c>c_(8p+b) = f_p g_b^(2^(8p))</c>.</summary>
    private static E[] Coefficients(ReadOnlySpan<E> f, ReadOnlySpan<E> g)
    {
        E[] coefficients = new E[Layout.KBits];
        E[] powers = g.ToArray();
        for (int p = 0; p < f.Length; p++)
        {
            for (int b = 0; b < powers.Length; b++) coefficients[p * powers.Length + b] = f[p] * powers[b];
            for (int b = 0; b < powers.Length; b++) powers[b] = Frobenius8(powers[b], 1);
        }
        return coefficients;
    }

    /// <summary>The weight <c>W(u) = Phi(eq(r, u))</c> at <c>r'</c>: <c>sum_k c_k prod_n (1 + r_n^(2^k) + r'_n)</c>.</summary>
    private static E Weight(E[] r, ReadOnlySpan<E> rPrime, E[] coefficients)
    {
        if (r.Length != rPrime.Length) throw new ArgumentException("ring switch weight at a point of another length");
        E total = E.Zero;
        E[] frobenius = (E[])r.Clone();
        foreach (E c in coefficients)
        {
            E product = c;
            for (int n = 0; n < frobenius.Length; n++)
            {
                product *= E.One + frobenius[n] + rPrime[n];
                frobenius[n] = frobenius[n].Square();
            }
            total += product;
        }
        return total;
    }

    /// <summary>The 64 claims <c>s[i] = z(i, point)</c> become the one dense claim <c>sum_u W(u) qkeccak(u) = target</c>:
    /// the target and W. One grind covers the map's challenges and the stacked opening's batching challenge.</summary>
    public static (E Target, Func<E[], E> Weight) Apply(E[] point, E[] s, Transcript transcript)
    {
        transcript.GrindCheck(Whir.BatchGrindingBits);
        E[] challenges = transcript.Samples(2 * MapWidth);
        E[] f = challenges[..MapWidth], g = challenges[MapWidth..];
        E[] coefficients = Coefficients(f, g);
        E target = Target(s, f, g);
        return (target, rPrime => Weight(point, rPrime, coefficients));
    }
}
