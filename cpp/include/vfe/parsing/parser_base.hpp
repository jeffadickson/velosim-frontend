#pragma once

#include <bit>
#include <cstddef>
#include <cstdint>
#include <optional>
#include <vector>

#include "vfe/diagnostics/diagnostics.hpp"
#include "vfe/parsing/preprocessor.hpp"
#include "vfe/parsing/token.hpp"
#include "vfe/util/contracts.hpp"

namespace vfe::parsing {

/// Base recursive-descent parser infrastructure with a zero-shift power-of-2 ring buffer.
class ParserBase {
public:
    explicit ParserBase(Preprocessor& preprocessor, size_t max_depth = 1024)
        VFE_PRE(max_depth > 0);

    Preprocessor& preprocessor() noexcept { return pp_; }
    util::Arena& arena() noexcept { return pp_.arena(); }
    diagnostics::Diagnostics& diagnostics() noexcept { return pp_.diagnostics(); }

    bool enter_recursion() {
        if (++depth_ > max_depth_) [[unlikely]] {
            --depth_;
            add_diag(diagnostics::DiagCode::ParseTreeTooDeep, peek().location);
            return false;
        }
        VFE_CONTRACT_ASSERT(depth_ <= max_depth_);
        return true;
    }

    void leave_recursion() noexcept
        VFE_PRE(depth_ > 0)
    {
        --depth_;
    }

    void add_diag(diagnostics::DiagCode code, text::SourceLocation loc) {
        pp_.diagnostics().add(code, loc);
    }

    template<typename T>
    void add_diag_arg(diagnostics::DiagCode code, text::SourceLocation loc, T&& arg) {
        pp_.diagnostics().add(code, loc) << std::forward<T>(arg);
    }

    const Token& peek() {
        if (count_ == 0) [[unlikely]] fill_buffer(0);
        VFE_CONTRACT_ASSERT(count_ > 0 && std::has_single_bit(buffer_.size()));
        return buffer_[head_];
    }

    const Token& peek_at(size_t offset) {
        if (count_ <= offset) [[unlikely]] fill_buffer(offset);
        VFE_CONTRACT_ASSERT(count_ > offset && mask_ == buffer_.size() - 1);
        return buffer_[(head_ + offset) & mask_];
    }

    TokenKind peek_kind() { return peek().kind; }
    TokenKind peek_kind_at(size_t offset) { return peek_at(offset).kind; }
    bool is_at_end() { return peek_kind() == TokenKind::EndOfFile; }
    uint64_t consumed_count() const noexcept { return consumed_count_; }

    Token consume() {
        if (count_ == 0) [[unlikely]] fill_buffer(0);
        VFE_CONTRACT_ASSERT(count_ > 0);
        Token tok = buffer_[head_];
        head_ = (head_ + 1) & mask_;
        count_--;
        consumed_count_++;
        if (skipped_trivia_.empty()) [[likely]]
            return tok;
        return attach_skipped_trivia(tok);
    }

    std::optional<Token> consume_if(TokenKind kind) {
        if (peek_kind() == kind) return consume();
        return std::nullopt;
    }

    Token consume_if_or_empty(TokenKind kind) {
        if (peek_kind() == kind) return consume();
        return Token::empty();
    }

    Token expect(TokenKind kind) {
        if (peek_kind() == kind) [[likely]]
            return consume();
        return expect_slow(kind);
    }

    void skip_token();
    void split_and_push_trailing(const Token& tok, size_t offset);
    Token consume_eof();

private:
    [[gnu::noinline]] void fill_buffer(size_t offset);
    [[gnu::noinline]] void grow(size_t min_capacity);
    [[gnu::noinline]] Token attach_skipped_trivia(Token tok);
    [[gnu::noinline]] Token expect_slow(TokenKind kind);

    Preprocessor& pp_;
    std::vector<Token> buffer_;
    size_t head_ = 0;
    size_t count_ = 0;
    size_t mask_ = 31;
    std::vector<Token> skipped_trivia_;
    uint64_t consumed_count_ = 0;
    size_t depth_ = 0;
    size_t max_depth_ = 1024;
};

} // namespace vfe::parsing
