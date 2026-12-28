#include "CoopLobbyRequestMailbox.h"
#include <array>
#include <cstring>

namespace asar::lobby_requests {
namespace {
struct Entry {
    WireEntry wire{};
    char path[256]{}, typeName[128]{};
    unsigned char body[MaxBodyBytes]{};
};
SRWLOCK gate = SRWLOCK_INIT;
std::array<Entry, MaxEntries> entries{};
uint64_t sequence{};
uint32_t lastThread{};

DWORD Copy(Entry& out, const char* path, const char* typeName, const void* body, size_t bytes) noexcept {
    __try {
        const auto pathBytes = strnlen_s(path, sizeof(out.path));
        const auto typeBytes = strnlen_s(typeName, sizeof(out.typeName));
        if (!pathBytes || pathBytes >= sizeof(out.path) || !typeBytes || typeBytes >= sizeof(out.typeName))
            return ERROR_BUFFER_OVERFLOW;
        memcpy(out.path, path, pathBytes); memcpy(out.typeName, typeName, typeBytes);
        if (bytes) memcpy(out.body, body, bytes);
        out.wire.pathBytes = static_cast<uint32_t>(pathBytes);
        out.wire.typeBytes = static_cast<uint32_t>(typeBytes);
        out.wire.bodyBytes = static_cast<uint32_t>(bytes);
        return ERROR_SUCCESS;
    } __except (EXCEPTION_EXECUTE_HANDLER) { return GetExceptionCode(); }
}
}

DWORD Record(uint32_t kind, uint32_t method, const char* path, const char* typeName,
    const void* body, size_t bodyBytes) noexcept {
    if (kind < 1 || kind > 3 || !path || !typeName || (!body && bodyBytes)) return ERROR_INVALID_PARAMETER;
    if (bodyBytes > MaxBodyBytes) return ERROR_BUFFER_OVERFLOW;
    // Stage before locking or overwriting an old slot. Invalid memory cannot
    // publish a partial entry or destroy an unacknowledged valid request.
    Entry staged{};
    const auto error = Copy(staged, path, typeName, body, bodyBytes);
    if (error) return error;
    staged.wire.kind = kind; staged.wire.method = method; staged.wire.threadId = GetCurrentThreadId();
    AcquireSRWLockExclusive(&gate);
    staged.wire.sequence = ++sequence;
    entries[(sequence - 1) % MaxEntries] = staged;
    lastThread = staged.wire.threadId;
    ReleaseSRWLockExclusive(&gate);
    return ERROR_SUCCESS;
}

DWORD Request(ProbeFrame& frame) noexcept {
    if (frame.requested != sizeof(Command)) return ERROR_INVALID_PARAMETER;
    Command c{}; memcpy(&c, frame.bytes, sizeof(c));
    if (c.size != sizeof(c) || c.version != 1 || c.action != Action || c.reserved) return ERROR_INVALID_PARAMETER;
    AcquireSRWLockShared(&gate);
    if (c.after > sequence) { ReleaseSRWLockShared(&gate); return ERROR_INVALID_PARAMETER; }
    Header header{sizeof(Header), 1, 0, lastThread, c.after, 0, 0};
    uint32_t poolBytes{};
    uint64_t first = c.after + 1;
    if (c.after < sequence) {
        const auto oldest = sequence > MaxEntries ? sequence - MaxEntries + 1 : 1;
        if (first < oldest) { first = oldest; header.truncated = 1; }
        for (auto n = first; n <= sequence && header.count < MaxEntries; ++n) {
            const auto& w = entries[(n - 1) % MaxEntries].wire;
            const auto added = w.pathBytes + w.typeBytes + w.bodyBytes;
            if (sizeof(Header) + (header.count + 1) * sizeof(WireEntry) + poolBytes + added > sizeof(frame.bytes)) break;
            ++header.count; poolBytes += added; header.next = n;
        }
    }
    header.size = static_cast<uint32_t>(sizeof(Header) + header.count * sizeof(WireEntry) + poolBytes);
    memcpy(frame.bytes, &header, sizeof(header));
    const auto poolAt = sizeof(Header) + header.count * sizeof(WireEntry);
    uint32_t offset{};
    for (uint32_t i = 0; i < header.count; ++i) {
        const auto& e = entries[(first + i - 1) % MaxEntries];
        auto w = e.wire; w.offset = offset;
        memcpy(frame.bytes + sizeof(Header) + i * sizeof(WireEntry), &w, sizeof(w));
        memcpy(frame.bytes + poolAt + offset, e.path, w.pathBytes); offset += w.pathBytes;
        memcpy(frame.bytes + poolAt + offset, e.typeName, w.typeBytes); offset += w.typeBytes;
        memcpy(frame.bytes + poolAt + offset, e.body, w.bodyBytes); offset += w.bodyBytes;
    }
    ReleaseSRWLockShared(&gate);
    frame.returned = header.size;
    return ERROR_SUCCESS;
}
}
