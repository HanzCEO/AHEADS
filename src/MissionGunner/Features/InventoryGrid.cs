using System.Collections.Generic;

namespace MissionGunner
{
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

        internal bool TryAdd(InventoryEntry entry)
        {
            if (Entries.Contains(entry) || !FindSpace(entry)) { return false; }
            Entries.Add(entry);
            return true;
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

        private bool FindSpace(InventoryEntry entry)
        {
            for (int orientation = 0; orientation < 2; orientation++)
            {
                for (int y = 0; y < Rows; y++)
                {
                    for (int x = 0; x < Columns; x++)
                    {
                        if (TryPlace(entry, x, y, orientation == 1)) { return true; }
                    }
                }
                if (!entry.CanRotate) { break; }
            }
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

        internal bool CanPlace(InventoryEntry entry, int x, int y, bool rotated)
        {
            int width = rotated ? entry.Height : entry.Width;
            int height = rotated ? entry.Width : entry.Height;
            if (x < 0 || y < 0 || x + width > Columns || y + height > Rows) { return false; }
            foreach (var other in Entries)
            {
                if (other == entry) { continue; }
                int right = System.Math.Min(x + width, other.X + other.Columns);
                int bottom = System.Math.Min(y + height, other.Y + other.Rows);
                for (int row = System.Math.Max(y, other.Y); row < bottom; row++)
                {
                    for (int col = System.Math.Max(x, other.X); col < right; col++)
                    {
                        if (entry.Occupies(col - x, row - y, rotated) &&
                            other.Occupies(col - other.X, row - other.Y, other.Rotated)) { return false; }
                    }
                }
            }
            return true;
        }
    }
}
