#pragma once
#include "NativePatchSet.h"
#include <windows.h>
#include <sstream>

namespace asar::campaign {

void ObserveTransitionState() noexcept;
void SynchronizeReportBindingTrial() noexcept;
void ObserveReportWindowState() noexcept;
void ServiceDeferredCoopReturn() noexcept;
bool IsManagedCoopPostGameReturnActive() noexcept;
bool IsCoopMatchReturnLatched() noexcept;

DWORD PrepareCoopReturnDispatchHook(unsigned char* image, asar::NativePatchSet& patches);
void AppendCompletionObserverEvidence(std::ostringstream& out, uint32_t postgameUi);

} // namespace asar::campaign
