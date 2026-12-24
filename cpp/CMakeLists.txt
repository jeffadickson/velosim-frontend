cmake_minimum_required(VERSION 3.20)
project(vfe_cpp LANGUAGES CXX)

include(CheckCXXCompilerFlag)

option(VFE_ENABLE_CONTRACTS "Enable C++26 contracts (-fcontracts)" ON)
option(VFE_ENABLE_NATIVE_SIMD "Enable native SIMD ISA (-march=native) for std::simd" ON)

set(CMAKE_CXX_EXTENSIONS OFF)

# Target C++26 (use /std:c++latest on MSVC, CMAKE_CXX_STANDARD 26 on CMake >= 3.29, or explicit -std=c++26)
if (MSVC)
    set(VFE_CXX26_FLAG "/std:c++latest")
elseif (CMAKE_VERSION VERSION_GREATER_EQUAL "3.29")
    set(CMAKE_CXX_STANDARD 26)
    set(CMAKE_CXX_STANDARD_REQUIRED ON)
else()
    check_cxx_compiler_flag("-std=c++26" COMPILER_SUPPORTS_CXX26)
    if (COMPILER_SUPPORTS_CXX26)
        set(VFE_CXX26_FLAG "-std=c++26")
    else()
        message(FATAL_ERROR "A C++26-capable compiler (e.g., GCC 14+ or Clang 18+) is required for vfe_cpp.")
    endif()
endif()

set(VFE_EXTRA_CXX_FLAGS "")
set(VFE_EXTRA_LINK_FLAGS "")
if (DEFINED VFE_CXX26_FLAG)
    list(APPEND VFE_EXTRA_CXX_FLAGS "${VFE_CXX26_FLAG}")
endif()

if (VFE_ENABLE_CONTRACTS AND NOT MSVC)
    set(CMAKE_REQUIRED_FLAGS "${VFE_CXX26_FLAG}")
    check_cxx_compiler_flag("-fcontracts" COMPILER_SUPPORTS_CONTRACTS)
    unset(CMAKE_REQUIRED_FLAGS)
    if (COMPILER_SUPPORTS_CONTRACTS)
        list(APPEND VFE_EXTRA_CXX_FLAGS "-fcontracts")
        # Passing -fcontracts at link time lets the GCC driver link libstdc++exp automatically
        list(APPEND VFE_EXTRA_LINK_FLAGS "-fcontracts")
        message(STATUS "vfe_cpp: C++26 contracts enabled (-fcontracts)")
    else()
        message(STATUS "vfe_cpp: compiler does not support -fcontracts; using fallback contract checks")
    endif()
endif()

if (VFE_ENABLE_NATIVE_SIMD AND NOT MSVC)
    check_cxx_compiler_flag("-march=native" COMPILER_SUPPORTS_MARCH_NATIVE)
    if (COMPILER_SUPPORTS_MARCH_NATIVE)
        list(APPEND VFE_EXTRA_CXX_FLAGS "-march=native")
        message(STATUS "vfe_cpp: native SIMD ISA enabled (-march=native)")
    endif()
endif()

add_library(vfe_cpp STATIC
    src/diagnostics/diag_code.g.cpp
    src/diagnostics/diagnostics.cpp
    src/numeric/sv_int.cpp
    src/parsing/lexer.cpp
    src/parsing/lexer_facts.cpp
    src/parsing/number_parser.cpp
    src/parsing/parser_base.cpp
    src/parsing/parser.cpp
    src/parsing/parser_expressions.cpp
    src/parsing/parser_members.cpp
    src/parsing/parser_statements.cpp
    src/parsing/preprocessor.cpp
    src/parsing/token.cpp
    src/parsing/token_kind.g.cpp
    src/syntax/all_syntax.g.cpp
    src/syntax/cst_serializer.cpp
    src/syntax/syntax_facts.cpp
    src/syntax/syntax_kind.g.cpp
    src/syntax/syntax_printer.cpp
    src/syntax/syntax_tree.cpp
    src/text/source_manager.cpp
    src/uhdm/build_cache.cpp
    src/uhdm/capnp_wire.cpp
    src/uhdm/elaborator.cpp
    src/uhdm/uhdm_graph.cpp
    src/uhdm/uhdm_schema.g.cpp
)

if (CMAKE_VERSION VERSION_GREATER_EQUAL "3.29" AND NOT MSVC)
    target_compile_features(vfe_cpp PUBLIC cxx_std_26)
endif()

# Older graphs defaulted every fork to join. Consumers must be able to
# reject those frontends before treating a zero join type as a barrier.
target_compile_definitions(vfe_cpp INTERFACE VFE_UHDM_FORK_JOIN_MODES=1 VFE_UHDM_FORK_CONTROLS=1
    VFE_UHDM_METHOD_LOCAL_LIFETIME=1)
target_include_directories(vfe_cpp PUBLIC
    ${CMAKE_CURRENT_SOURCE_DIR}/include
)

if (VFE_EXTRA_CXX_FLAGS)
    target_compile_options(vfe_cpp PUBLIC ${VFE_EXTRA_CXX_FLAGS})
endif()
if (VFE_EXTRA_LINK_FLAGS)
    target_link_options(vfe_cpp PUBLIC ${VFE_EXTRA_LINK_FLAGS})
endif()

if (MSVC)
    target_compile_options(vfe_cpp PRIVATE /W4)
else()
    target_compile_options(vfe_cpp PRIVATE -Wall -Wextra -Wpedantic)
endif()

add_executable(vfe-cpp
    src/cli/main.cpp
)
target_link_libraries(vfe-cpp PRIVATE vfe_cpp)
if (WIN32)
    target_link_options(vfe-cpp PRIVATE "LINKER:/STACK:16777216")
endif()
if (NOT MSVC)
    target_compile_options(vfe-cpp PRIVATE -Wall -Wextra -Wpedantic)
endif()

add_executable(vfe_cpp_tests
    tests/test_main.cpp
)
target_link_libraries(vfe_cpp_tests PRIVATE vfe_cpp)
if (WIN32)
    target_link_options(vfe_cpp_tests PRIVATE "LINKER:/STACK:16777216")
endif()
if (NOT MSVC)
    target_compile_options(vfe_cpp_tests PRIVATE -Wall -Wextra -Wpedantic)
endif()

enable_testing()
add_test(NAME vfe_cpp_tests COMMAND vfe_cpp_tests)
