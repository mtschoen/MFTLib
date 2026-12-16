cmake_minimum_required(VERSION 3.20)
project(MFTLibNative CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)
set(CMAKE_CXX_VISIBILITY_PRESET hidden)

option(MFTLIB_ENABLE_COVERAGE "Enable gcov/gcovr coverage instrumentation (POSIX only)" OFF)

if(MFTLIB_ENABLE_COVERAGE AND UNIX)
    # The parser and the synthetic generator update the counters from several worker threads. The default counter
    # update is not atomic, so racing increments are lost and gcov's derived block counts can go negative, which
    # gcovr reports as unhit lines that tests do run. Atomic updates make the counts exact.
    include(CheckCXXCompilerFlag)
    check_cxx_compiler_flag(-fprofile-update=atomic MFTLIB_HAS_ATOMIC_PROFILE_UPDATE)
    if(NOT MFTLIB_HAS_ATOMIC_PROFILE_UPDATE)
        message(FATAL_ERROR "MFTLIB_ENABLE_COVERAGE needs a compiler that supports -fprofile-update=atomic (GCC 7 or later)")
    endif()
    add_compile_options(--coverage -fprofile-update=atomic -O0 -g)
    add_link_options(--coverage)
endif()

set(SOURCES
    core/test_hooks.cpp
    core/test_hooks_volume_reads.cpp
    mft/mft.cpp
    mft/mft.dump_input.cpp
    mft/mft.inline_content.cpp
    mft/mft_synthetic.cpp
)

if(WIN32)
    list(APPEND SOURCES
        usn/usn_journal.cpp
        core/platform_win32.cpp
    )
else()
    list(APPEND SOURCES
        core/platform_posix.cpp
    )
endif()

add_library(MFTLibNative SHARED ${SOURCES})

target_include_directories(MFTLibNative PRIVATE
    ${CMAKE_CURRENT_SOURCE_DIR}
)

if(UNIX)
    target_compile_options(MFTLibNative PRIVATE
        -Wall -Wextra -Wno-unused-parameter
    )
    target_link_libraries(MFTLibNative PRIVATE pthread)
endif()
