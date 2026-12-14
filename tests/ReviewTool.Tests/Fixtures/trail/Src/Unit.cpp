#include "Unit.h"

void Unit::Heal(int amount)
{
    stats_.hp += amount;
    ext::Clamp(stats_.hp);
}

void Warrior::Act(int tick)
{
    Heal(tick);
}

void Mage::Act(int tick)
{
    stats_.mp -= tick;
}
