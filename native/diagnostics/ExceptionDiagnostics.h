#pragma once
#include <windows.h>
namespace asar {
struct GpuObservation;
void InitializeExceptionDiagnostics() noexcept;
void ShutdownExceptionDiagnostics() noexcept;
void RecordFirstChanceException(EXCEPTION_POINTERS*) noexcept;
void RecordNativeExit(DWORD, const void*) noexcept;
bool RecordGpuObservation(const GpuObservation&, HRESULT) noexcept;
void DrainExceptionObservations() noexcept;
}
