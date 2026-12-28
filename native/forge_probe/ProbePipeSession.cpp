#include "ProbePipeSession.h"

namespace {
template <bool IsWrite>
bool transferExactOverlapped(HANDLE pipe, void* buffer, size_t totalBytes, HANDLE ioEvent, HANDLE stopEvent) noexcept {
    auto* bytes = static_cast<unsigned char*>(buffer);
    size_t offset = 0;
    while (offset < totalBytes) {
        if (WaitForSingleObject(stopEvent, 0) == WAIT_OBJECT_0) return false;
        ResetEvent(ioEvent);
        OVERLAPPED ov{};
        ov.hEvent = ioEvent;
        const DWORD chunk = static_cast<DWORD>(totalBytes - offset);
        DWORD transferred = 0;
        const BOOL ok = IsWrite
            ? WriteFile(pipe, bytes + offset, chunk, &transferred, &ov)
            : ReadFile(pipe, bytes + offset, chunk, &transferred, &ov);
        if (!ok) {
            if (GetLastError() != ERROR_IO_PENDING) return false;
            HANDLE waits[2] = { stopEvent, ioEvent };
            if (WaitForMultipleObjects(2, waits, FALSE, INFINITE) != WAIT_OBJECT_0 + 1) {
                CancelIoEx(pipe, &ov);
                DWORD cancelledBytes = 0;
                (void)GetOverlappedResult(pipe, &ov, &cancelledBytes, TRUE);
                return false;
            }
            if (!GetOverlappedResult(pipe, &ov, &transferred, FALSE)) return false;
        }
        if (transferred == 0) return false;
        offset += transferred;
    }
    return true;
}

} // namespace

void ServeProbePipeFrames(HANDLE pipe, HANDLE stop, HANDLE ioEvent,
    ProbePipeMessage& message, ProbeDispatch dispatch) noexcept {
    while (WaitForSingleObject(stop, 0) != WAIT_OBJECT_0) {
        if (!transferExactOverlapped<false>(pipe, &message, sizeof(message), ioEvent, stop)) return;
        const auto request = message.header;
        if (request.magic != kProbePipeEnvelopeMagic || request.version != kProbePipeEnvelopeVersion) return;

        message.frame.error = dispatch(&message.frame);
        message.header = request;
        if (!transferExactOverlapped<true>(pipe, &message, sizeof(message), ioEvent, stop)) return;
    }
}
