// Read every producer through the independent UHDM library, including
// Surelog. Only single-top ANSI logic ports are in this comparison.
#include <uhdm/Serializer.h>
#include <uhdm/uhdm.h>
#include <uhdm/vpi_uhdm.h>
#include <iostream>
#include <charconv>
#include <map>
#include <stdexcept>
#include <string>

using namespace UHDM;

// Silently guessing a bound would turn a missing typespec into a match.
static int bound(const expr* e) {
    if (!dynamic_cast<const constant*>(e)) throw std::runtime_error("nonconstant bound");
    auto s = e->VpiDecompile();
    int n{};
    auto end = s.data() + s.size();
    auto r = std::from_chars(s.data(), end, n);
    if (r.ec != std::errc{} || r.ptr != end) throw std::runtime_error("bound encoding");
    return n;
}

template<class T>
static void inspect(T* signal) {
    auto* ref = signal->Typespec();
    auto* type = ref ? dynamic_cast<const logic_typespec*>(ref->Actual_typespec()) : nullptr;
    if (!type) throw std::runtime_error("missing logic type");
    auto* ranges = type->Ranges();
    if (!ranges) ranges = signal->Ranges();
    int64_t width = 1;
    std::string shape;
    if (ranges) for (auto* axis : *ranges) {
        int64_t l = bound(axis->Left_expr()), r = bound(axis->Right_expr());
        auto size = std::abs(l-r)+1;
        if (size > INT32_MAX/width) throw std::runtime_error("width overflow");
        width *= size;
        shape += "[" + std::to_string(l) + ":" + std::to_string(r) + "]";
    }
    if (signal->VpiSize() > 0 && width != signal->VpiSize())
        throw std::runtime_error("storage width disagrees with range");
    std::cout << (signal->VpiSigned() || type->VpiSigned()) << '\t' << width << '\t' << shape << '\n';
}

int main(int argc, char** argv) try {
    if (argc!=2) return 2;
    Serializer serializer;
    auto designs = serializer.Restore(std::string(argv[1]));
    if (designs.size()!=1) return 3;
    auto* root = static_cast<const design*>(reinterpret_cast<uhdm_handle*>(designs[0])->object);
    auto* tops = root->TopModules();
    if (!tops || tops->size()!=1) return 4;
    auto* top = tops->front();
    if (!top->Ports() || top->Ports()->empty()) return 5;
    auto name = top->VpiName();
    if (name.starts_with("work@")) name.remove_prefix(5);
    std::cout << name << '\n';
    for (auto* p : *top->Ports()) {
        std::cout << p->VpiName() << '\t' << p->VpiDirection() << '\t';
        int found = 0;
        auto visit = [&](auto* nodes) {
            if (nodes) for (auto* n : *nodes) if (n->VpiName()==p->VpiName()) {
                if (auto* v = dynamic_cast<const logic_var*>(n)) inspect(v);
                else if (auto* w = dynamic_cast<const logic_net*>(n)) inspect(w);
                else throw std::runtime_error("unsupported storage");
                ++found;
            }
        };
        visit(top->Variables());
        visit(top->Nets());
        if (found!=1) return 6;
    }
    return 0;
} catch (const std::exception& e) {
    std::cerr << e.what() << '\n';
    return 7;
}
