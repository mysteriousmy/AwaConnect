# The SDK compiles its own OpenSSL PAL when StaticOpenSslLinking is enabled.
# Link feature probes against the target archives. A compile-only check would
# incorrectly enable functions that the selected OpenSSL build omits.
set(CMAKE_SYSTEM_NAME Linux)
set(CMAKE_SYSTEM_PROCESSOR "$ENV{AWA_CPU}")
set(CMAKE_SYSROOT "$ENV{AWA_SYSROOT}")
set(CMAKE_C_COMPILER_TARGET "${CMAKE_SYSTEM_PROCESSOR}-linux-musl")
set(CMAKE_EXE_LINKER_FLAGS_INIT "-fuse-ld=lld -nostdlib -static \"${CMAKE_SYSROOT}/usr/lib/crt1.o\"")
set(CMAKE_C_STANDARD_LIBRARIES_INIT "-lc -lbuiltins")
set(CMAKE_FIND_ROOT_PATH_MODE_LIBRARY ONLY)
set(CMAKE_FIND_ROOT_PATH_MODE_INCLUDE ONLY)
set(CMAKE_FIND_ROOT_PATH_MODE_PACKAGE ONLY)
set(OPENSSL_USE_STATIC_LIBS TRUE)
# __FILE__ appears in a few native diagnostics. Keep the local NuGet cache path out of releases.
set(CMAKE_C_FLAGS_INIT "-ffile-prefix-map=${CMAKE_SOURCE_DIR}=/runtime/openssl")
set(CMAKE_BUILD_TYPE Release)
