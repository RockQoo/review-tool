#include "Unit.h"

void Update(Unit& unit, int tick)
{
    Stats before = unit.stats_;
    unit.Act(tick);
    unit.Heal(before.hp);
}
