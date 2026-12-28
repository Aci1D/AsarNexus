#pragma once
#include <string>
#include <string_view>

namespace dsprobe::vfs::routing {
std::wstring toLowerAscii(std::wstring_view input);
std::wstring normalizeRootDir(std::wstring_view dir);
bool pathIsEqualOrUnder(std::wstring_view path, std::wstring_view root);
}
