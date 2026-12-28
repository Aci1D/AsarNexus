#pragma once

#include "CoopLocalSubscription.h"

#include <cstddef>
#include <cstdint>

namespace asar::coop_local {

// The Forge consumer reads only these TransportMessage virtual slots:
//   +0x28 Size()
//   +0x38 Read(outTask, destination, count)
// The remaining six slots fail closed. The concrete object and its shared
// owner are owned by this module; no ServiceLink socket object or native vptr
// is retained.
inline constexpr uint32_t kCoopLocalPushMessageVtableSlots = 8;
inline constexpr size_t kCoopLocalPushMessageSizeSlot = 0x28;
inline constexpr size_t kCoopLocalPushMessageReadSlot = 0x38;

// Copies snapshot bytes verbatim into an independent TransportMessage owner.
// The caller supplies an already encoded push payload; this factory does not
// parse it or add a subject.
bool CreateCoopLocalPushMessageFromBytes(const void* data, size_t size,
                                         TransportMessage& message) noexcept;

// Copies grant.snapshot verbatim into an independent TransportMessage owner.
// The caller supplies a complete, already encoded LobbySessionParameters
// LobbyMessage; this factory does not parse it or add a subject.
bool CreateCoopLocalPushMessage(const CoopLobbyGrantOwned& current,
                                TransportMessage& message) noexcept;

// Validates the exact ServiceLink size-task factory used by Read(). Hook code
// must require this before installing or delivering a local push message;
// checking only the MessageFactory function pointers does not prove that the
// native reader can produce its required task<uint64_t>.
bool CoopLocalPushMessageReady() noexcept;

// Decrements the self-owned shared_ptr control block. Only pairs returned by
// CreateCoopLocalPushMessage are owned inputs. Empty pairs are accepted, and
// dereferences of foreign malformed pairs are guarded from faults before the
// input is cleared; callers must not rely on release of an arbitrary owner.
void ReleaseCoopLocalPushMessage(TransportMessage& message) noexcept;

// Adapter for Subscription::Deliver. This only constructs and releases the
// message; registration and delivery remain outside this factory.
MessageFactory CoopLocalPushMessageFactory() noexcept;


} // namespace asar::coop_local
