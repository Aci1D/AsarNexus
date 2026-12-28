#pragma once
#include "ProbeProtocol.h"
#include <cstddef>
#include <cstdint>

// Probe op39 action 37 (FP C3). Replaces Halo 5 Forge's IAT pointers to
// XboxLiveServicesWrapperLib_Release_UWP.dll game-session document calls
// (JoinGameSessionDocument, LeaveGameSessionDocument, GetCorrelationId).
// Granted/local tuples complete synchronously on the calling thread with false /
// empty string and zero public HTTP traffic; foreign tuples forward intact to
// the original Wrapper export.

DWORD CoopSessionDocumentBoundaryRequest(ProbeFrame& frame) noexcept;
void ServiceCoopSessionDocumentBoundary() noexcept;
