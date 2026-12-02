using System.Collections.Generic;

namespace OpenS4L.Server.Game.Data
{
    public class ItemInfo
    {
        public ItemNumber ItemNumber { get; set; }
        public string Name { get; set; }
        public Gender Gender { get; set; }

        public string Image { get; set; }

        /// <summary>
        /// For an esper chip, what it fits (item.x7 &lt;esperchip apply_category apply_sub_category
        /// weapon_type&gt;): category 1 costume / 2 weapon; 0 = not a chip.
        /// </summary>
        public int EsperChipCategory { get; set; }
        public int EsperChipSubCategory { get; set; }
        public int EsperChipWeaponType { get; set; }

        public override string ToString()
        {
            return Name + " - " + ItemNumber;
        }
    }

    public class ItemInfoAction : ItemInfo
    {
        public float RequiredMP { get; set; }
        public float DecrementMP { get; set; }
        public float DecrementMPDelay { get; set; }
        public IList<float> ValuesF { get; set; }
        public IList<int> Values { get; set; }

        public ItemInfoAction()
        {
            ValuesF = new List<float>();
            Values = new List<int>();
        }
    }

    public class ItemInfoWeapon : ItemInfo
    {
        public byte Type { get; set; }

        /// <summary>_eu_weapon.x7 ability category (1..8), also the weapon enchant effect lower_category.</summary>
        public byte Category { get; set; }
        public float RateOfFire { get; set; }
        public float Power { get; set; }
        public float MoveSpeedRate { get; set; }
        public float AttackMoveSpeedRate { get; set; }
        public int MagazineCapacity { get; set; }
        public int CrackedMagazineCapacity { get; set; }
        public int MaxAmmo { get; set; }
        public float Accuracy { get; set; }
        public float Range { get; set; }
        public bool SupportSniperMode { get; set; }
        public bool SniperModeFov { get; set; }
        public float AutoTargetDistance { get; set; }
    }
}
