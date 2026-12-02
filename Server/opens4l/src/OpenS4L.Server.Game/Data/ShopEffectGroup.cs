using System.Collections.Generic;
using System.Linq;
using OpenS4L.Database.Game;

namespace OpenS4L.Server.Game.Data
{
    public class ShopEffectGroup
    {
        public int Id { get; set; }
        public string Name { get; set; }
        public uint PreviewEffect { get; set; }
        public IList<ShopEffect> Effects { get; set; }

        public ShopEffectGroup(int id, string name, uint previewEffect, IList<ShopEffect> effects)
        {
            Id = id;
            Name = name;
            PreviewEffect = previewEffect;
            Effects = effects;
        }

        public ShopEffectGroup(ShopEffectGroupEntity entity)
        {
            Id = entity.Id;
            Name = entity.Name;
            PreviewEffect = entity.PreviewEffect;
            Effects = entity.ShopEffects.Select(x => new ShopEffect(x)).ToList();
        }

        public ShopEffect GetEffect(int id)
        {
            return Effects.FirstOrDefault(x => x.Id == id);
        }

        public ShopEffect GetEffectByEffect(uint effect)
        {
            return Effects.FirstOrDefault(x => x.Effect == effect);
        }
    }
}
