using System.Collections.Generic;

namespace MissionGunner
{
    internal static class EquipmentSlots
    {
        internal const int FirstGear = 2;
        internal const int Count = 5;

        internal static int Mask(InventoryItemDefinition definition, int slot, int slots = Count)
        {
            slots = System.Math.Min(slots, Count);
            if (definition == null || slot < 0 || slot >= slots) { return 0; }
            if (slot < FirstGear) { return 1 << slot; }

            int span = System.Math.Min(slots - FirstGear, System.Math.Max(definition.Width, definition.Height));
            int first = System.Math.Min(slot, slots - span);
            return ((1 << span) - 1) << first;
        }
    }

    internal sealed class InventoryEntry
    {
        internal InventoryItemDefinition Item;
        internal WeaponManager.WeaponEntry Weapon;
        internal Inventory.Ammo Ammo;
        internal int X;
        internal int Y;
        internal bool Rotated;

        internal InventoryItemDefinition Definition { get { return Item ?? InventoryApi.DescribeWeapon(Weapon); } }
        internal int Width { get { return Inventory.UseFootprints && Definition != null ? Definition.Width : 1; } }
        internal int Height { get { return Inventory.UseFootprints && Definition != null ? Definition.Height : 1; } }
        internal bool Irregular { get { return Inventory.UseFootprints && Definition != null && Definition.IsIrregular; } }
        internal bool CanRotate { get { return Width != Height || Irregular; } }
        internal int Columns { get { return Rotated ? Height : Width; } }
        internal int Rows { get { return Rotated ? Width : Height; } }

        internal static int WeaponWidth(WeaponManager.WeaponEntry weapon)
        {
            if (weapon == null || weapon.slot == WeaponManager.WeaponSlot.Gear) { return 1; }
            return weapon.slot == WeaponManager.WeaponSlot.Primary ? 4 : 2;
        }

        internal static int WeaponHeight(WeaponManager.WeaponEntry weapon)
        {
            return weapon != null && (weapon.slot == WeaponManager.WeaponSlot.Primary ||
                weapon.slot == WeaponManager.WeaponSlot.LargeGear) ? 2 : 1;
        }

        internal bool Occupies(int x, int y, bool rotated)
        {
            if (!Irregular) { return true; }
            return rotated ? Definition.OccupiesCell(y, Height - 1 - x) : Definition.OccupiesCell(x, y);
        }
    }

    internal sealed class InventoryGrid
    {
        internal const int Columns = 6;
        internal const int Rows = 6;
        internal readonly List<InventoryEntry> Entries = new List<InventoryEntry>();

        internal bool CanAdd(InventoryEntry entry)
        {
            int x, y;
            bool rotated;
            return !Entries.Contains(entry) && FindSpace(entry, out x, out y, out rotated);
        }

        internal bool TryAdd(InventoryEntry entry)
        {
            int x, y;
            bool rotated;
            return !Entries.Contains(entry) && FindSpace(entry, out x, out y, out rotated) &&
                TryAddAt(entry, x, y, rotated);
        }

        internal bool TryAddCopies(InventoryItemDefinition item, int quantity)
        {
            int start = Entries.Count;
            if (quantity <= 0 || quantity > Columns * Rows - start) { return false; }
            for (int i = 0; i < quantity; i++)
            {
                if (TryAdd(new InventoryEntry { Item = item })) { continue; }
                Entries.RemoveRange(start, Entries.Count - start);
                return false;
            }
            return true;
        }

        private bool FindSpace(InventoryEntry entry, out int x, out int y, out bool rotated)
        {
            for (int orientation = 0; orientation < (entry.CanRotate ? 2 : 1); orientation++)
            {
                rotated = orientation == 1;
                for (y = 0; y < Rows; y++)
                {
                    for (x = 0; x < Columns; x++)
                    {
                        if (CanPlace(entry, x, y, rotated)) { return true; }
                    }
                }
            }
            x = y = -1;
            rotated = false;
            return false;
        }

        internal bool TryPlace(InventoryEntry entry, int x, int y, bool rotated)
        {
            if (!CanPlace(entry, x, y, rotated)) { return false; }
            entry.X = x;
            entry.Y = y;
            entry.Rotated = rotated;
            return true;
        }

        internal bool TryAddAt(InventoryEntry entry, int x, int y, bool rotated)
        {
            if (Entries.Contains(entry) || !TryPlace(entry, x, y, rotated)) { return false; }
            Entries.Add(entry);
            return true;
        }

        internal bool CanReorder(InventoryEntry entry, int x, int y, bool rotated, out InventoryEntry swap)
        {
            swap = null;
            if (!Entries.Contains(entry)) { return false; }
            if (CanPlace(entry, x, y, rotated)) { return true; }

            foreach (var other in Entries)
            {
                if (other == entry || !Overlaps(entry, x, y, rotated, other, other.X, other.Y, other.Rotated) ||
                    !CanPlace(entry, x, y, rotated, other) ||
                    !CanPlace(other, entry.X, entry.Y, other.Rotated, entry) ||
                    Overlaps(entry, x, y, rotated, other, entry.X, entry.Y, other.Rotated)) { continue; }
                swap = other;
                return true;
            }
            return false;
        }

        internal bool TryReorder(InventoryEntry entry, int x, int y, bool rotated)
        {
            InventoryEntry swap;
            if (!CanReorder(entry, x, y, rotated, out swap)) { return false; }
            if (swap != null)
            {
                swap.X = entry.X;
                swap.Y = entry.Y;
            }
            entry.X = x;
            entry.Y = y;
            entry.Rotated = rotated;
            return true;
        }

        internal bool CanPlace(InventoryEntry entry, int x, int y, bool rotated, InventoryEntry ignore = null)
        {
            int width = rotated ? entry.Height : entry.Width;
            int height = rotated ? entry.Width : entry.Height;
            if (x < 0 || y < 0 || x + width > Columns || y + height > Rows) { return false; }
            foreach (var other in Entries)
            {
                if (other == entry || other == ignore) { continue; }
                if (Overlaps(entry, x, y, rotated, other, other.X, other.Y, other.Rotated)) { return false; }
            }
            return true;
        }

        private static bool Overlaps(InventoryEntry first, int x, int y, bool rotated,
            InventoryEntry second, int otherX, int otherY, bool otherRotated)
        {
            int right = System.Math.Min(x + (rotated ? first.Height : first.Width),
                otherX + (otherRotated ? second.Height : second.Width));
            int bottom = System.Math.Min(y + (rotated ? first.Width : first.Height),
                otherY + (otherRotated ? second.Width : second.Height));
            for (int row = System.Math.Max(y, otherY); row < bottom; row++)
            {
                for (int col = System.Math.Max(x, otherX); col < right; col++)
                {
                    if (first.Occupies(col - x, row - y, rotated) &&
                        second.Occupies(col - otherX, row - otherY, otherRotated))
                    {
                        return true;
                    }
                }
            }
            return false;
        }
    }
}
