#pragma once
#include <windows.h>
#include <d3d12.h>
#include <sstream>
#include <string>
#include <algorithm>

namespace asar::dred {
template<class T> bool read(const T* address, T& value) noexcept {
    SIZE_T bytes{};
    return address && ReadProcessMemory(GetCurrentProcess(), address, &value, sizeof(value), &bytes) && bytes == sizeof(value);
}
inline std::string name(const char* narrow, const wchar_t* wide) {
    // Bound borrowed strings and escape non-ASCII instead of emitting bad UTF-8.
    std::ostringstream out; out << '"';
    for (size_t i = 0; i < 160; ++i) {
        unsigned value{};
        if (narrow) { unsigned char c{}; if (!read(reinterpret_cast<const unsigned char*>(narrow) + i, c)) break; value = c; }
        else if (wide) { wchar_t c{}; if (!read(wide + i, c)) break; value = static_cast<unsigned>(c); }
        else break;
        if (!value) break;
        if (value == '"' || value == '\\') out << '\\' << static_cast<char>(value);
        else if (value >= 32 && value < 127) out << static_cast<char>(value);
        else { char escape[7]{}; sprintf_s(escape, "\\u%04x", value); out << escape; }
    }
    out << '"'; return out.str();
}
// DRED retains at most 65536 commands, not BreadcrumbCount ring entries.
inline uint32_t historyIndex(uint32_t logical) noexcept { return logical % 65536u; }
template<class Emit> bool breadcrumbs(const D3D12_AUTO_BREADCRUMB_NODE* head, uint32_t attempt, Emit emit) {
    uint32_t index{};
    while (head && index < 256) {
        D3D12_AUTO_BREADCRUMB_NODE node{}; const bool readable = read(head, node);
        std::ostringstream out;
        out << "{\"event\":\"render.dred-breadcrumb\",\"attempt\":" << attempt << ",\"index\":" << index
            << ",\"node\":" << reinterpret_cast<uintptr_t>(head) << ",\"readable\":" << (readable ? "true" : "false");
        if (readable) {
            uint32_t last{}; const bool progress = read(node.pLastBreadcrumbValue, last);
            out << ",\"commandList\":" << reinterpret_cast<uintptr_t>(node.pCommandList) << ",\"queue\":" << reinterpret_cast<uintptr_t>(node.pCommandQueue)
                << ",\"commandListName\":" << name(node.pCommandListDebugNameA, node.pCommandListDebugNameW)
                << ",\"queueName\":" << name(node.pCommandQueueDebugNameA, node.pCommandQueueDebugNameW)
                << ",\"count\":" << node.BreadcrumbCount << ",\"progressReadable\":" << (progress ? "true" : "false") << ",\"completed\":" << last;
            const bool valid = progress && last <= node.BreadcrumbCount;
            out << ",\"progressValid\":" << (valid ? "true" : "false") << ",\"incomplete\":" << (valid && last < node.BreadcrumbCount ? "true" : "false") << ",\"ops\":[";
            bool comma{};
            if (valid && node.pCommandHistory) {
                const auto firstRetained = node.BreadcrumbCount > 65536 ? node.BreadcrumbCount - 65536 : 0;
                const auto begin = (std::max)(firstRetained, last > 4 ? last - 4 : 0);
                const auto end = static_cast<uint32_t>((std::min)(static_cast<uint64_t>(node.BreadcrumbCount), static_cast<uint64_t>(last) + 5));
                for (auto logical = begin; logical < end; ++logical) {
                    D3D12_AUTO_BREADCRUMB_OP op{}; const bool ok = read(node.pCommandHistory + historyIndex(logical), op);
                    if (comma) out << ','; comma = true;
                    out << "{\"logicalIndex\":" << logical << ",\"readable\":" << (ok ? "true" : "false")
                        << ",\"op\":" << (ok ? static_cast<uint32_t>(op) : 0xffffffffu) << '}';
                }
            }
            out << ']';
        }
        out << '}'; if (!emit(out.str())) return false;
        ++index; if (!readable) break; head = node.pNext;
    }
    return emit("{\"event\":\"render.dred-breadcrumb-end\",\"attempt\":" + std::to_string(attempt) + ",\"nodes\":" + std::to_string(index) +
        ",\"truncated\":" + (head ? "true" : "false") + "}");
}
template<class Emit> bool allocations(const D3D12_DRED_ALLOCATION_NODE* head, const char* kind, uint32_t attempt, Emit emit) {
    uint32_t index{};
    while (head && index < 128) {
        D3D12_DRED_ALLOCATION_NODE node{}; const bool readable = read(head, node);
        std::ostringstream out;
        out << "{\"event\":\"render.dred-allocation\",\"attempt\":" << attempt << ",\"kind\":\"" << kind << "\",\"index\":" << index
            << ",\"node\":" << reinterpret_cast<uintptr_t>(head) << ",\"readable\":" << (readable ? "true" : "false");
        if (readable) out << ",\"type\":" << static_cast<uint32_t>(node.AllocationType) << ",\"name\":" << name(node.ObjectNameA, node.ObjectNameW);
        out << '}'; if (!emit(out.str())) return false;
        ++index; if (!readable) break; head = node.pNext;
    }
    return emit("{\"event\":\"render.dred-allocation-end\",\"attempt\":" + std::to_string(attempt) + ",\"kind\":\"" + kind + "\",\"nodes\":" +
        std::to_string(index) + ",\"truncated\":" + (head ? "true" : "false") + "}");
}
}
