#pragma once

#include <cassert>
#include <string_view>

// ============================================================================
// C++26 Contracts portability & enforcement layer
//
// Supports:
//  - C++26 P2900 contracts (`__cpp_contracts >= 202502L`: pre/post/contract_assert)
//  - GCC 14/15 C++26 `-fcontracts` (`__cpp_contracts >= 201906L`: [[pre:]]/[[post:]]/[[assert:]])
//  - Graceful fallback when compiled without contract support
// ============================================================================

#if defined(__cpp_contracts) && __cpp_contracts >= 202502L
    #define VFE_HAS_CONTRACTS 1
    #define VFE_PRE(cond) pre(cond)
    #define VFE_POST(ret, cond) post(ret: cond)
    #define VFE_CONTRACT_ASSERT(cond) contract_assert(cond)
#elif defined(__cpp_contracts) && __cpp_contracts >= 201906L
    #define VFE_HAS_CONTRACTS 1
    #define VFE_PRE(cond) [[pre: cond]]
    #define VFE_POST(ret, cond) [[post ret: cond]]
    #define VFE_CONTRACT_ASSERT(cond) [[assert: cond]]
#else
    #define VFE_HAS_CONTRACTS 0
    #define VFE_PRE(cond)
    #define VFE_POST(ret, cond)
    #define VFE_CONTRACT_ASSERT(cond) assert(cond)
#endif

// C++26 P2741R3 user-generated static_assert messages
#if defined(__cpp_static_assert) && __cpp_static_assert >= 202306L
    #define VFE_STATIC_ASSERT_MSG(cond, msg_sv) static_assert((cond), (msg_sv))
#else
    #define VFE_STATIC_ASSERT_MSG(cond, msg_sv) static_assert((cond))
#endif

// C++26 P2169R4 placeholder variables (`_`)
#if defined(__cpp_placeholder_variables) && __cpp_placeholder_variables >= 202306L
    #define VFE_HAS_PLACEHOLDER_VARS 1
#else
    #define VFE_HAS_PLACEHOLDER_VARS 0
#endif

VFE_STATIC_ASSERT_MSG(sizeof(void*) >= 4,
                        std::string_view("vfe-cpp requires at least a 32-bit target"));
