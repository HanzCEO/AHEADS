using System.Collections.Generic;

namespace MissionGunner
{
    internal sealed class InventoryStack
    {
        internal InventoryItemDefinition Item;
        internal WeaponManager.WeaponEntry Weapon;
        internal Inventory.Ammo Ammo;
        internal int Quantity = 1;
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
        internal readonly List<InventoryStack> Stacks = new List<InventoryStack>();

        internal bool TryAdd(InventoryStack stack)
        {
            int remaining = stack.Quantity;
            if (stack.Item != null)
            {
                foreach (var stored in Stacks)
                {
                    if (stored.Item != stack.Item) { continue; }
                    remaining = System.Math.Max(0, remaining - (stack.Item.MaxStack - stored.Quantity));
                    if (remaining == 0) { break; }
                }
            }

            // Reserve a cell before changing any existing stacks. Full pickups either fit or leave
            // the original stack and the player's backpack intact.
            if (remaining > 0 && !FindSpace(stack)) { return false; }

            if (stack.Item != null)
            {
                foreach (var stored in Stacks)
                {
                    if (stored.Item != stack.Item) { continue; }
                    int transfer = System.Math.Min(stack.Quantity, stack.Item.MaxStack - stored.Quantity);
                    stored.Quantity += transfer;
                    stack.Quantity -= transfer;
                    if (stack.Quantity == 0) { return true; }
                }
            }
            Stacks.Add(stack);
            return true;
        }

        private bool FindSpace(InventoryStack stack)
        {
            for (int orientation = 0; orientation < 2; orientation++)
            {
                for (int y = 0; y < Rows; y++)
                {
                    for (int x = 0; x < Columns; x++)
                    {
                        if (TryPlace(stack, x, y, orientation == 1)) { return true; }
                    }
                }
                if (!stack.CanRotate) { break; }
            }
            return false;
        }

        internal bool TryPlace(InventoryStack stack, int x, int y, bool rotated)
        {
            if (!CanPlace(stack, x, y, rotated)) { return false; }
            stack.X = x;
            stack.Y = y;
            stack.Rotated = rotated;
            return true;
        }

        internal bool TryAddAt(InventoryStack stack, int x, int y, bool rotated)
        {
            if (Stacks.Contains(stack) || !TryPlace(stack, x, y, rotated)) { return false; }
            Stacks.Add(stack);
            return true;
        }

        internal InventoryStack At(int x, int y)
        {
            foreach (var stack in Stacks)
            {
                if (x >= stack.X && y >= stack.Y && x < stack.X + stack.Columns && y < stack.Y + stack.Rows &&
                    stack.Occupies(x - stack.X, y - stack.Y, stack.Rotated)) { return stack; }
            }
            return null;
        }

        internal bool CanPlace(InventoryStack stack, int x, int y, bool rotated)
        {
            int width = rotated ? stack.Height : stack.Width;
            int height = rotated ? stack.Width : stack.Height;
            if (x < 0 || y < 0 || x + width > Columns || y + height > Rows) { return false; }
            foreach (var other in Stacks)
            {
                if (other == stack) { continue; }
                int right = System.Math.Min(x + width, other.X + other.Columns);
                int bottom = System.Math.Min(y + height, other.Y + other.Rows);
                for (int row = System.Math.Max(y, other.Y); row < bottom; row++)
                {
                    for (int col = System.Math.Max(x, other.X); col < right; col++)
                    {
                        if (stack.Occupies(col - x, row - y, rotated) &&
                            other.Occupies(col - other.X, row - other.Y, other.Rotated)) { return false; }
                    }
                }
            }
            return true;
        }
    }
}
