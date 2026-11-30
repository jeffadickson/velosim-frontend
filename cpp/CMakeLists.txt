cmake_minimum_required(VERSION 3.20)
project(slang_cpp LANGUAGES CXX)

include(CheckCXXCompilerFlag)

option(SLANG_ENABLE_CONTRACTS "Enable C++26 contracts (-fcontracts)" ON)
option(SLANG_ENABLE_NATIVE_SIMD "Enable native SIMD ISA (-march=native) for std::simd" ON)

set(CMAKE_CXX_EXTENSIONS OFF)

# Target C++26 (use CMAKE_CXX_STANDARD 26 on CMake >= 3.29, or explicit -std=c++26 on older CMake)
if (CMAKE_VERSION VERSION_GREATER_EQUAL "3.29")
    set(CMAKE_CXX_STANDARD 26)
    set(CMAKE_CXX_STANDARD_REQUIRED ON)
else()
    check_cxx_compiler_flag("-std=c++26" COMPILER_SUPPORTS_CXX26)
    if (COMPILER_SUPPORTS_CXX26)
        set(SLANG_CXX26_FLAG "-std=c++26")
    elseif (MSVC)
        set(SLANG_CXX26_FLAG "/std:c++latest")
    else()
        message(FATAL_ERROR "A C++26-capable compiler (e.g., GCC 14+ or Clang 18+) is required for slang_cpp.")
    endif()
endif()

set(SLANG_EXTRA_CXX_FLAGS "")
set(SLANG_EXTRA_LINK_FLAGS "")
if (DEFINED SLANG_CXX26_FLAG)
    list(APPEND SLANG_EXTRA_CXX_FLAGS "${SLANG_CXX26_FLAG}")
endif()

if (SLANG_ENABLE_CONTRACTS AND NOT MSVC)
    set(CMAKE_REQUIRED_FLAGS "${SLANG_CXX26_FLAG}")
    check_cxx_compiler_flag("-fcontracts" COMPILER_SUPPORTS_CONTRACTS)
    unset(CMAKE_REQUIRED_FLAGS)
    if (COMPILER_SUPPORTS_CONTRACTS)
        list(APPEND SLANG_EXTRA_CXX_FLAGS "-fcontracts")
        # Passing -fcontracts at link time lets the GCC driver link libstdc++exp automatically
        list(APPEND SLANG_EXTRA_LINK_FLAGS "-fcontracts")
        message(STATUS "slang_cpp: C++26 contracts enabled (-fcontracts)")
    else()
        message(STATUS "slang_cpp: compiler does not support -fcontracts; using fallback contract checks")
    endif()
endif()

if (SLANG_ENABLE_NATIVE_SIMD AND NOT MSVC)
    check_cxx_compiler_flag("-march=native" COMPILER_SUPPORTS_MARCH_NATIVE)
    if (COMPILER_SUPPORTS_MARCH_NATIVE)
        list(APPEND SLANG_EXTRA_CXX_FLAGS "-march=native")
        message(STATUS "slang_cpp: native SIMD ISA enabled (-march=native)")
    endif()
endif()

add_library(slang_cpp STATIC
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
    src/uhdm/capnp_wire.cpp
    src/uhdm/elaborator.cpp
    src/uhdm/uhdm_graph.cpp
    src/uhdm/uhdm_schema.g.cpp
)

target_include_directories(slang_cpp PUBLIC
    ${CMAKE_CURRENT_SOURCE_DIR}/include
)

if (SLANG_EXTRA_CXX_FLAGS)
    target_compile_options(slang_cpp PUBLIC ${SLANG_EXTRA_CXX_FLAGS})
endif()
if (SLANG_EXTRA_LINK_FLAGS)
    target_link_options(slang_cpp PUBLIC ${SLANG_EXTRA_LINK_FLAGS})
endif()

if (MSVC)
    target_compile_options(slang_cpp PRIVATE /W4)
else()
    target_compile_options(slang_cpp PRIVATE -Wall -Wextra -Wpedantic)
endif()

add_executable(slang-cpp
    src/cli/main.cpp
)
target_link_libraries(slang-cpp PRIVATE slang_cpp)
if (NOT MSVC)
    target_compile_options(slang-cpp PRIVATE -Wall -Wextra -Wpedantic)
endif()

add_executable(slang_cpp_tests
    tests/test_main.cpp
)
target_link_libraries(slang_cpp_tests PRIVATE slang_cpp)
if (NOT MSVC)
    target_compile_options(slang_cpp_tests PRIVATE -Wall -Wextra -Wpedantic)
endif()

enable_testing()
add_test(NAME slang_cpp_tests COMMAND slang_cpp_tests)
