#pragma once
#include "ProbeProtocol.h"

// Optional standalone update adapter for FP-I / FP-L. No campaign cache or
// campaign-page work is installed. A campaign bridge already owning this call
// can be borrowed; its own update already services CoopBridge.
DWORD CoopUpdateRequest(ProbeFrame& frame) noexcept;
