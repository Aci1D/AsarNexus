#pragma once
#include "AbiContracts.h"

using ProbeDispatch = DWORD(WINAPI*)(ProbeFrame*) noexcept;
void ServeProbePipeFrames(HANDLE pipe, HANDLE stop, HANDLE ioEvent,
    ProbePipeMessage& message, ProbeDispatch dispatch) noexcept;
