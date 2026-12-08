#include "vfe/parsing/parser_base.hpp"

#include "vfe/parsing/lexer_facts.hpp"

namespace vfe::parsing {

ParserBase::ParserBase(Preprocessor& preprocessor, size_t max_depth)
    : pp_(preprocessor), buffer_(32), mask_(31), max_depth_(max_depth) {}

void ParserBase::fill_buffer(size_t offset) {
    size_t needed = offset + 1;
    if (needed > buffer_.size())
        grow(needed);
    while (count_ < needed) {
        buffer_[(head_ + count_) & mask_] = pp_.next();
        count_++;
    }
}

void ParserBase::grow(size_t min_capacity) {
    size_t new_cap = buffer_.size() * 2;
    while (new_cap < min_capacity) new_cap *= 2;
    std::vector<Token> next(new_cap);
    for (size_t i = 0; i < count_; i++)
        next[i] = buffer_[(head_ + i) & mask_];
    buffer_ = std::move(next);
    head_ = 0;
    mask_ = new_cap - 1;
}

Token ParserBase::attach_skipped_trivia(Token tok) {
    auto skipped_span = pp_.arena().copy_vec(skipped_trivia_);
    skipped_trivia_.clear();

    std::vector<Trivia> tr;
    tr.reserve(tok.trivia.size() + 1);
    tr.push_back(Trivia::from_skipped_tokens(skipped_span));
    tr.insert(tr.end(), tok.trivia.begin(), tok.trivia.end());
    return tok.with_trivia(pp_.arena().copy_vec(tr));
}

Token ParserBase::expect_slow(TokenKind kind) {
    auto loc = peek().location;
    auto expected = LexerFacts::get_token_kind_text(kind);
    if (!expected.empty())
        add_diag_arg(diagnostics::DiagCode::ExpectedToken, loc, expected);
    else if (kind == TokenKind::Identifier)
        add_diag(diagnostics::DiagCode::ExpectedIdentifier, loc);
    else
        add_diag_arg(diagnostics::DiagCode::ExpectedToken, loc, to_string(kind));
    return Token::create_missing(kind, loc);
}

void ParserBase::skip_token() {
    if (peek_kind() == TokenKind::EndOfFile) return;
    if (count_ == 0) fill_buffer(0);
    skipped_trivia_.push_back(buffer_[head_]);
    head_ = (head_ + 1) & mask_;
    count_--;
    consumed_count_++;
}

void ParserBase::split_and_push_trailing(const Token& tok, size_t offset) {
    std::vector<Token> trailing;
    Lexer::split_tokens(pp_.arena(), pp_.options().lexer_options, pp_.current_keyword_version(),
                        tok, offset, pp_.diagnostics(), trailing);
    if (trailing.empty()) return;

    size_t total = count_ + trailing.size();
    if (total > buffer_.size()) grow(total);
    for (size_t i = trailing.size(); i-- > 0;) {
        head_ = (head_ - 1) & mask_;
        buffer_[head_] = trailing[i];
        count_++;
    }
}

Token ParserBase::consume_eof() {
    while (peek_kind() != TokenKind::EndOfFile) skip_token();
    return consume();
}

} // namespace vfe::parsing
