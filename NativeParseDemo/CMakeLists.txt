cmake_minimum_required(VERSION 3.20)
project(NativeParseDemo CXX)

# Built by scripts/build-linux.sh and scripts/coverage-linux.sh after the native library, beside it.
# MFTLIB_NATIVE_LIBRARY is the path of libMFTLibNative.so (.dylib on macOS); the program lands in that directory and
# finds the library through $ORIGIN (@loader_path on macOS), so a copy of both files in one directory runs anywhere.
set(MFTLIB_NATIVE_LIBRARY "" CACHE FILEPATH "Path of the MFTLibNative shared library")
if(NOT EXISTS "${MFTLIB_NATIVE_LIBRARY}")
    message(FATAL_ERROR "Set MFTLIB_NATIVE_LIBRARY to an existing MFTLibNative shared library, not '${MFTLIB_NATIVE_LIBRARY}'.")
endif()
get_filename_component(NATIVE_DIRECTORY "${MFTLIB_NATIVE_LIBRARY}" DIRECTORY)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)
set(CMAKE_RUNTIME_OUTPUT_DIRECTORY "${NATIVE_DIRECTORY}")
set(CMAKE_BUILD_WITH_INSTALL_RPATH ON)
if(APPLE)
    set(CMAKE_INSTALL_RPATH "@loader_path")
else()
    set(CMAKE_INSTALL_RPATH "$ORIGIN")
endif()

add_executable(NativeParseDemo main.cpp)
target_compile_options(NativeParseDemo PRIVATE -Wall -Wextra)
target_link_libraries(NativeParseDemo PRIVATE "${MFTLIB_NATIVE_LIBRARY}")
