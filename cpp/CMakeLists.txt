cmake_minimum_required(VERSION 3.20)
project(slang_cpp LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 23)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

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
