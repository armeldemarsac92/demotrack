namespace Demotrack.Core.Collect;

// Le format « compress » d'Unix (.Z), que .NET ne sait pas lire. La DILA l'a employé jusqu'en 2015.
internal static class Lzw
{
    private const int Header = 3, FirstBits = 9, Clear = 256;

    internal static bool Is(ReadOnlySpan<byte> content) => content is [0x1f, 0x9d, _, ..];

    internal static byte[] Expand(byte[] packed)
    {
        if (!Is(packed))
            throw new InvalidDataException("Ce fichier n'est pas au format compress.");
        var (most, blocks) = (packed[2] & 0x1f, (packed[2] & 0x80) != 0);
        if (most is < FirstBits or > 16)
            throw new InvalidDataException($"Le format compress ne connaît pas {most} bits.");
        var (before, last) = (new int[1 << most], new byte[1 << most]);
        for (var i = 0; i < Clear; i++)
            last[i] = (byte)i;
        var (output, word) = (new MemoryStream(packed.Length * 4), new Stack<byte>());
        var (bits, next, previous, first) = (FirstBits, blocks ? Clear + 1 : Clear, -1, (byte)0);
        // Les codes vont par groupes de huit. Quand leur taille change, le reste du groupe est vide.
        var (group, position) = (Header * 8L, Header * 8L);
        while (position + bits <= packed.Length * 8L)
        {
            var code = Read(position, bits);
            position += bits;
            if (blocks && code == Clear)
            {
                (next, previous) = (Clear + 1, -1);
                Resize(FirstBits);
                continue;
            }
            if (code > next || code == next && previous < 0)
                throw new InvalidDataException("Le fichier compress est abîmé.");
            // Un code pas encore connu est le mot précédent, suivi de sa première lettre.
            var at = code;
            if (code == next)
            {
                word.Push(first);
                at = previous;
            }
            for (; at >= Clear; at = before[at])
                word.Push(last[at]);
            word.Push(first = (byte)at);
            while (word.TryPop(out var letter))
                output.WriteByte(letter);
            if (previous >= 0 && next < 1 << most)
            {
                (before[next], last[next]) = (previous, first);
                next++;
            }
            previous = code;
            if (next == 1 << bits && bits < most)
                Resize(bits + 1);
        }
        return output.ToArray();

        void Resize(int size)
        {
            var whole = bits * 8L;
            position = group + (position - group + whole - 1) / whole * whole;
            (group, bits) = (position, size);
        }

        int Read(long bit, int size)
        {
            var value = 0;
            for (var i = 0; i < 3 && (bit >> 3) + i < packed.Length; i++)
                value |= packed[(bit >> 3) + i] << (8 * i);
            return value >> (int)(bit & 7) & (1 << size) - 1;
        }
    }
}
