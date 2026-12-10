using System;

namespace MissionGunner
{
    /// <summary>The loaded magazine's rounds live on the weapon. Its slot here is always empty.</summary>
    internal sealed class MagazinePack
    {
        internal const int MaxCount = 256;

        internal int Capacity { get; private set; }
        internal int Selected { get; private set; }
        internal int Count { get { return _rounds.Length; } }
        internal int Reserve { get; private set; }
        internal int Room { get { return (Count - 1) * Capacity - Reserve; } }

        private int[] _rounds;

        internal MagazinePack(int capacity, int count, int reserve)
        {
            Capacity = capacity;
            _rounds = new int[count];
            Supply(reserve);
        }

        private MagazinePack(MagazinePack source)
        {
            Capacity = source.Capacity;
            Selected = source.Selected;
            Reserve = source.Reserve;
            _rounds = (int[])source._rounds.Clone();
        }

        internal MagazinePack Copy() { return new MagazinePack(this); }
        internal int RoundsAt(int index) { return _rounds[index]; }

        internal static long CountForReserve(int capacity, int reserve)
        {
            return 1 + ((long)reserve + capacity - 1) / capacity;
        }

        // Vanilla and scripted reloads expose reserve rounds, so their HUD groups the reserve by capacity.
        internal static int DisplayCount(int capacity, int startingReserve, int reserve)
        {
            return (int)Math.Min(MaxCount, CountForReserve(capacity, Math.Max(startingReserve, reserve)));
        }

        internal static int DisplayRounds(int capacity, int reserve, int spareIndex)
        {
            return (int)Math.Max(0, Math.Min(capacity, reserve - (long)spareIndex * capacity));
        }

        internal int Ready
        {
            get
            {
                int count = 0;
                foreach (int rounds in _rounds)
                {
                    if (rounds > 0) { count++; }
                }
                return count;
            }
        }

        internal int Exchange(int loaded, bool skipEmpty, bool preferFullest, bool keepChambered)
        {
            if (Reserve == 0) { return loaded; }

            int incoming = (Selected + 1) % Count;
            for (int offset = 1; (preferFullest || skipEmpty) && offset < Count; offset++)
            {
                int index = (Selected + offset) % Count;
                if (preferFullest)
                {
                    if (_rounds[index] > _rounds[incoming]) { incoming = index; }
                }
                else if (_rounds[index] > 0)
                {
                    incoming = index;
                    break;
                }
            }
            if (preferFullest && loaded >= _rounds[incoming]) { return loaded; }

            int chambered = keepChambered && loaded > 0 ? 1 : 0;
            int outgoing = loaded - chambered;
            int nextLoaded = _rounds[incoming] + chambered;
            Reserve += outgoing - _rounds[incoming];
            _rounds[Selected] = outgoing;
            _rounds[incoming] = 0;
            Selected = incoming;
            return nextLoaded;
        }

        internal int Supply(int rounds)
        {
            int remaining = rounds;
            for (int offset = 1; offset < Count && remaining > 0; offset++)
            {
                int index = (Selected + offset) % Count;
                int amount = Math.Min(remaining, Capacity - _rounds[index]);
                _rounds[index] += amount;
                remaining -= amount;
            }
            Reserve += rounds - remaining;
            return rounds - remaining;
        }

        /// <summary>
        /// Appends one more magazine to the pack, filled with <paramref name="rounds"/>. This is a
        /// magazine the soldier was issued, not rounds poured into the ones he already has. It takes
        /// a new slot on the HUD and keeps its own round count. Returns the rounds added.
        /// </summary>
        internal int Add(int rounds)
        {
            if (Count >= MaxCount) { return 0; }
            int amount = Math.Max(0, Math.Min(rounds, Capacity));
            var grown = new int[Count + 1];
            Array.Copy(_rounds, grown, _rounds.Length);
            grown[_rounds.Length] = amount;
            _rounds = grown;
            Reserve += amount;
            return amount;
        }

        internal void Drain(int rounds)
        {
            int remaining = rounds;
            for (int offset = Count - 1; offset > 0 && remaining > 0; offset--)
            {
                int index = (Selected + offset) % Count;
                int amount = Math.Min(remaining, _rounds[index]);
                _rounds[index] -= amount;
                remaining -= amount;
            }
            Reserve -= rounds - remaining;
        }
    }
}
