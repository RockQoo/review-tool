#pragma once
#include "../Lib/Ext.h"

// 트레일 테스트 예제: 가상 함수(구현 2개), 구조체 필드, 범위 밖 헤더
struct Stats { int hp = 0; int mp = 0; };

class Unit
{
public:
    virtual ~Unit() = default;
    virtual void Act(int tick) = 0;
    void Heal(int amount);
    Stats stats_;
};

class Warrior : public Unit
{
public:
    void Act(int tick) override;
};

class Mage : public Unit
{
public:
    void Act(int tick) override;
};
