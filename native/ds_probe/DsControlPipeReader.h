#pragma once
#include <windows.h>
#include <cstdint>
#include <cstring>
#include "DsProbe.h"

namespace dsprobe {

enum class ControlReadStatus { Idle, Updated, Failed };

class ControlFrameReader {
public:
    static constexpr size_t kHeaderBytes = 8;
    static constexpr DWORD kDefaultPartialTimeoutMs = 500;
    static constexpr DWORD kDefaultReadWaitMs = 500;

    void reset() noexcept {
        filled_ = 0;
        expectedBytes_ = 0;
        partialStartMs_ = 0;
    }

    size_t bufferedBytes() const noexcept { return filled_; }
    size_t expectedBytes() const noexcept { return expectedBytes_; }

    static bool readChunkOverlapped(
        HANDLE pipe,
        void* destination,
        DWORD bytesToRead,
        DWORD timeoutMs,
        DWORD* outRead) noexcept {
        if (outRead) *outRead = 0;
        if (pipe == INVALID_HANDLE_VALUE || !destination || bytesToRead == 0) return false;
        OVERLAPPED ov{};
        ov.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        if (!ov.hEvent) return false;

        DWORD received{};
        BOOL ok = ReadFile(pipe, destination, bytesToRead, &received, &ov);
        if (!ok) {
            if (GetLastError() == ERROR_IO_PENDING) {
                if (WaitForSingleObject(ov.hEvent, timeoutMs) == WAIT_OBJECT_0) {
                    ok = GetOverlappedResult(pipe, &ov, &received, FALSE);
                } else {
                    CancelIoEx(pipe, &ov);
                    GetOverlappedResult(pipe, &ov, &received, TRUE);
                    ok = FALSE;
                }
            }
        }
        CloseHandle(ov.hEvent);
        if (!ok || received == 0) return false;
        if (outRead) *outRead = received;
        return true;
    }

    ControlReadStatus poll(
        HANDLE pipe,
        uint64_t nowMs,
        DWORD readWaitMs = kDefaultReadWaitMs,
        DWORD partialTimeoutMs = kDefaultPartialTimeoutMs) noexcept {
        if (pipe == INVALID_HANDLE_VALUE) return ControlReadStatus::Failed;

        bool updated = false;
        constexpr int kMaxStepsPerPoll = 32;
        for (int step = 0; step < kMaxStepsPerPoll; ++step) {
            DWORD available{};
            if (!PeekNamedPipe(pipe, nullptr, 0, nullptr, &available, nullptr))
                return ControlReadStatus::Failed;

            if (available == 0) {
                if (filled_ > 0 && nowMs >= partialStartMs_ &&
                    (nowMs - partialStartMs_) >= partialTimeoutMs) {
                    reset();
                    return ControlReadStatus::Failed;
                }
                return updated ? ControlReadStatus::Updated : ControlReadStatus::Idle;
            }

            if (filled_ == 0) {
                partialStartMs_ = nowMs;
            } else if (nowMs >= partialStartMs_ && (nowMs - partialStartMs_) >= partialTimeoutMs) {
                reset();
                return ControlReadStatus::Failed;
            }

            const size_t target = (filled_ < kHeaderBytes) ? kHeaderBytes : expectedBytes_;
            const DWORD remaining = static_cast<DWORD>(target - filled_);
            const DWORD toRead = available < remaining ? available : remaining;
            const DWORD elapsed = (nowMs >= partialStartMs_) ? static_cast<DWORD>(nowMs - partialStartMs_) : 0;
            const DWORD budgetLeft = elapsed < partialTimeoutMs ? (partialTimeoutMs - elapsed) : 1;
            const DWORD waitMs = readWaitMs < budgetLeft ? readWaitMs : budgetLeft;

            DWORD got{};
            if (!readChunkOverlapped(pipe, buffer_ + filled_, toRead, waitMs, &got)) {
                reset();
                return ControlReadStatus::Failed;
            }
            filled_ += got;

            if (filled_ == kHeaderBytes && expectedBytes_ == 0) {
                if (!parseHeaderBytes()) {
                    reset();
                    return ControlReadStatus::Failed;
                }
            }

            if (expectedBytes_ != 0 && filled_ == expectedBytes_) {
                const bool applied = protocolControl(buffer_, expectedBytes_);
                reset();
                if (!applied) return ControlReadStatus::Failed;
                updated = true;
            }
        }
        return updated ? ControlReadStatus::Updated : ControlReadStatus::Idle;
    }

private:
    bool parseHeaderBytes() noexcept {
        uint32_t magic{};
        uint16_t version{};
        uint16_t bytes{};
        memcpy(&magic, buffer_, sizeof(magic));
        memcpy(&version, buffer_ + 4, sizeof(version));
        memcpy(&bytes, buffer_ + 6, sizeof(bytes));
        if (magic != 0x31435344) return false;
        if (version == 1 && bytes == sizeof(ProtocolCommand)) {
            expectedBytes_ = sizeof(ProtocolCommand);
            return true;
        }
        if (version == 2 && bytes == sizeof(ProtocolCommandV2)) {
            expectedBytes_ = sizeof(ProtocolCommandV2);
            return true;
        }
        return false;
    }

    uint8_t buffer_[sizeof(ProtocolCommandV2)]{};
    size_t filled_{};
    size_t expectedBytes_{};
    uint64_t partialStartMs_{};
};

} // namespace dsprobe
