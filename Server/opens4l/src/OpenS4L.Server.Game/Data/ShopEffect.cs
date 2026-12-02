using OpenS4L.Database.Game;

namespace OpenS4L.Server.Game.Data
{
    public class ShopEffect
    {
        public int Id { get; set; }
        public uint Effect { get; set; }

        public ShopEffect(int id, uint effect)
        {
            Id = id;
            Effect = effect;
        }

        public ShopEffect(ShopEffectEntity entity)
        {
            Id = entity.Id;
            Effect = entity.Effect;
        }
    }
}
