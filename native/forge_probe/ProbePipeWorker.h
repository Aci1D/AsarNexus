#pragma once
#include "AbiContracts.h"

extern "C" __declspec(dllexport) DWORD WINAPI AsarStartProbePipe(ProbePipeInit* init) noexcept;
