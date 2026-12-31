#include "pch.h"

#define AISLOP_TU_FRAGMENT
// NOLINTBEGIN(bugprone-suspicious-include) -- component-as-TU pattern: this owner
// TU is deliberately assembled from .cpp fragments included in dependency order.
// One scope lets later fragments reuse earlier internal helpers, such as the inline reader's LoadVolumeLayout,
// without giving those helpers external linkage or declarations in a shared header.
// ReSharper disable CppUnusedIncludeDirective -- fragments are compiled here, not headers
#include "mft.ntfs_io.cpp"
#include "mft.links.cpp"
#include "mft.records.cpp"
#include "mft.parse_core.cpp"
#include "mft.layout.cpp"
#include "mft.parse.cpp"
#include "mft.inline_volume.cpp"
#include "mft.inline_records.cpp"
// ReSharper restore CppUnusedIncludeDirective
// NOLINTEND(bugprone-suspicious-include)
#undef AISLOP_TU_FRAGMENT
