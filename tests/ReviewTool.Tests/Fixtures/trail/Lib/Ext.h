#pragma once

// 분석 범위(include: Src/**) 밖의 헤더. 트레일에서 "외부 정의"로 보여야 한다.
namespace ext
{
inline void Clamp(int& value)
{
    if (value < 0)
    {
        value = 0;
    }
}
}
