#pragma once
#include <cstdint>
#include <vector>

// A callback may synchronously erase its owner. Never retain an iterator or
// dereference its pointer after the callback; resolve by stable id again.
template <class Sessions, class Before, class After>
void visitSessionsSafely(Sessions& sessions, Before before, After after) {
    std::vector<uint64_t> ids;
    for (const auto& session : sessions)
        ids.push_back(session->id);
    for (auto id : ids) {
        auto find = [&]() {
            for (const auto& session : sessions)
                if (session->id == id)
                    return session.get();
            return static_cast<typename Sessions::value_type::element_type*>(nullptr);
        };
        if (auto* session = find())
            before(*session);
        if (auto* session = find())
            after(*session);
    }
}
