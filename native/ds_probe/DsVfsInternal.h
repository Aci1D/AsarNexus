#pragma once
#include "DsVfs.h"
#include "DsVfsStdio.h"
#include <span>
#include <string>
#include <string_view>

namespace dsprobe::vfs::detail {

std::wstring acpToWide(const char* text);
std::wstring getCurrentDirectorySafe();
RouteDecision evaluateRuntime(std::wstring_view rawPath, bool isWriteIntent);
void recordRedirectTier(VfsTier tier) noexcept;
const VfsConfig& activeConfig() noexcept;
std::span<const HookEntry> win32Hooks(HMODULE kernel32) noexcept;

} // namespace dsprobe::vfs::detail
