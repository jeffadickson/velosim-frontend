#pragma once

#include <cstddef>
#include <cstdint>
#include <optional>
#include <span>
#include <string>
#include <type_traits>

#include "slang/parsing/token.hpp"
#include "slang/syntax/syntax_kind.g.hpp"
#include "slang/text/source_location.hpp"

namespace slang::syntax {

struct SyntaxNode;
class CstJsonVisitor;
class SyntaxPrinter;

/// Generated jump-table dispatchers over all 391 concrete CST node kinds (zero vtables!).
void write_cst_json_node(const SyntaxNode& node, CstJsonVisitor& visitor);
void print_syntax_node(const SyntaxNode& node, SyntaxPrinter& printer);
std::optional<parsing::Token> first_token_of(const SyntaxNode& node) noexcept;
std::optional<parsing::Token> last_token_of(const SyntaxNode& node) noexcept;

/// Base of the zero-vtable, trivially-destructible Concrete Syntax Tree hierarchy.
struct SyntaxNode {
    SyntaxKind kind;

    constexpr explicit SyntaxNode(SyntaxKind k) noexcept : kind(k) {}

    text::SourceRange source_range() const noexcept {
        auto first = first_token_of(*this);
        auto last = last_token_of(*this);
        if (first && last)
            return {first->location, last->range().end};
        return text::SourceRange::no_location();
    }

    std::string to_source_string() const;
};

/// Tagged child representing either a SyntaxNode* or a Token (trivially copyable).
struct SyntaxChild {
    bool is_node_ = false;
    union {
        const SyntaxNode* node_;
        parsing::Token token_;
    };

    constexpr SyntaxChild() noexcept : is_node_(false), token_() {}
    constexpr explicit SyntaxChild(const SyntaxNode* n) noexcept : is_node_(true), node_(n) {}
    constexpr explicit SyntaxChild(parsing::Token t) noexcept : is_node_(false), token_(t) {}

    constexpr bool is_node() const noexcept { return is_node_; }
    constexpr bool is_token() const noexcept { return !is_node_; }
    constexpr const SyntaxNode* node() const noexcept { return node_; }
    constexpr const parsing::Token& token() const noexcept { return token_; }
};

/// Element of a SeparatedSyntaxList<T>: either a T* or a separator Token.
template<typename T>
struct SyntaxElement {
    bool is_node_ = false;
    union {
        T* node_;
        parsing::Token token_;
    };

    constexpr SyntaxElement() noexcept : is_node_(false), token_() {}
    constexpr SyntaxElement(T* n) noexcept : is_node_(true), node_(n) {}
    constexpr SyntaxElement(parsing::Token t) noexcept : is_node_(false), token_(t) {}

    constexpr bool is_node() const noexcept { return is_node_; }
    constexpr bool is_token() const noexcept { return !is_node_; }
    constexpr T* node() const noexcept { return node_; }
    constexpr const parsing::Token& token() const noexcept { return token_; }
};

struct InvalidNodeSyntax final : SyntaxNode {
    std::span<const SyntaxChild> children;

    constexpr explicit InvalidNodeSyntax(std::span<const SyntaxChild> ch) noexcept
        : SyntaxNode(SyntaxKind::Unknown), children(ch) {}
};

/// Arena-backed view of tokens.
class TokenList {
public:
    constexpr TokenList() noexcept = default;
    constexpr explicit TokenList(std::span<const parsing::Token> toks) noexcept : tokens_(toks) {}

    static constexpr TokenList empty_list() noexcept { return TokenList{}; }

    constexpr const parsing::Token* begin() const noexcept { return tokens_.data(); }
    constexpr const parsing::Token* end() const noexcept { return tokens_.data() + tokens_.size(); }
    constexpr size_t size() const noexcept { return tokens_.size(); }
    constexpr bool empty() const noexcept { return tokens_.empty(); }
    constexpr const parsing::Token& operator[](size_t i) const noexcept { return tokens_[i]; }
    constexpr std::span<const parsing::Token> span() const noexcept { return tokens_; }

private:
    std::span<const parsing::Token> tokens_{};
};

/// Arena-backed list of T* CST nodes.
template<typename T>
class SyntaxList {
public:
    constexpr SyntaxList() noexcept = default;
    constexpr explicit SyntaxList(std::span<T* const> items) noexcept : items_(items) {}

    static constexpr SyntaxList empty_list() noexcept { return SyntaxList{}; }

    constexpr T* const* begin() const noexcept { return items_.data(); }
    constexpr T* const* end() const noexcept { return items_.data() + items_.size(); }
    constexpr size_t size() const noexcept { return items_.size(); }
    constexpr bool empty() const noexcept { return items_.empty(); }
    constexpr T* operator[](size_t i) const noexcept { return items_[i]; }
    constexpr std::span<T* const> span() const noexcept { return items_; }

private:
    std::span<T* const> items_{};
};

/// Arena-backed list of interleaved T* nodes and separator Tokens.
template<typename T>
class SeparatedSyntaxList {
public:
    constexpr SeparatedSyntaxList() noexcept = default;
    constexpr explicit SeparatedSyntaxList(std::span<const SyntaxElement<T>> elems) noexcept
        : elements_(elems) {}

    static constexpr SeparatedSyntaxList empty_list() noexcept { return SeparatedSyntaxList{}; }

    struct NodeIterator {
        const SyntaxElement<T>* cur;
        const SyntaxElement<T>* end;

        constexpr void advance_to_node() noexcept {
            while (cur < end && !cur->is_node()) ++cur;
        }
        constexpr T* operator*() const noexcept { return cur->node(); }
        constexpr NodeIterator& operator++() noexcept { ++cur; advance_to_node(); return *this; }
        constexpr bool operator!=(const NodeIterator& other) const noexcept { return cur != other.cur; }
    };

    constexpr NodeIterator begin() const noexcept {
        NodeIterator it{elements_.data(), elements_.data() + elements_.size()};
        it.advance_to_node();
        return it;
    }
    constexpr NodeIterator end() const noexcept {
        return NodeIterator{elements_.data() + elements_.size(), elements_.data() + elements_.size()};
    }
    constexpr T* first_node() const noexcept {
        for (const auto& el : elements_)
            if (el.is_node()) return el.node();
        return nullptr;
    }

    constexpr size_t size() const noexcept { return elements_.size(); }
    constexpr bool empty() const noexcept { return elements_.empty(); }
    constexpr const SyntaxElement<T>& operator[](size_t i) const noexcept { return elements_[i]; }
    constexpr std::span<const SyntaxElement<T>> elements() const noexcept { return elements_; }

private:
    std::span<const SyntaxElement<T>> elements_{};
};

static_assert(std::is_trivially_destructible_v<SyntaxNode>);
static_assert(std::is_trivially_destructible_v<SyntaxChild>);
static_assert(std::is_trivially_destructible_v<TokenList>);

} // namespace slang::syntax
