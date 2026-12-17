#pragma once

#include <array>
#include <cstdint>
#include <filesystem>
#include <fstream>
#include <optional>
#include <span>
#include <string>
#include <unordered_map>
#include <vector>

#include "remoteflash/crypto.h"
#include "remoteflash/protocol.h"

// Who an upload belongs to.
//
// A client that presents a SessionOpen nonce keeps its uploads across a
// reconnect: the nonce is the resume identity, and a different client cannot
// collide with or resume somebody else's partial file.
//
// A client without a nonce (nonce 0, which several clients may use at the same
// time) has no such identity, so its uploads are keyed by the host session id
// instead. File ids are small per-client counters, so two nonce-less clients
// would otherwise pick the same id and write into each other's file; the
// separate namespace makes that impossible. Such an upload cannot be resumed
// after its session ends.
struct UploadOwner {
    uint64_t id = 0;
    bool bySession = false;  // `id` is a host session id rather than a client nonce
    bool operator==(const UploadOwner&) const = default;
};

inline UploadOwner uploadOwner(uint64_t sessionNonce, uint64_t sessionId) {
    return sessionNonce != 0 ? UploadOwner{sessionNonce, false} : UploadOwner{sessionId, true};
}

struct IncomingFile {
    std::fstream out;
    std::filesystem::path path;  // kept so a retired upload can be reopened for resume
    UploadOwner owner;            // who may resume or cancel this upload
    uint32_t chunkCount = 0;
    uint64_t fileSize = 0;
    uint32_t received = 0;
    std::vector<uint64_t> bitmap;
    uint64_t lastTouchedUs = 0;
    uint64_t retiredAtUs = 0;  // nonzero: session ended, state kept for resume
    std::string displayName;
    std::string targetDir;  // canonical target directory; empty: the default receive directory
    uint8_t flags = 0;      // kFileMetaFlagClipboard for private clipboard staging
    bool hasHash = false;
    std::array<uint8_t, remoteflash::kFileHashSize> hash{};
    bool verifying = false;
    bool verified = false;
    uint64_t verifyOffset = 0;
    std::optional<remoteflash::FileHasher> hasher;
    std::ifstream verifyIn;
};

// What the network thread must report back as a FileResult. `fileId`/`part`
// are parsed even when the body is rejected so the sender can correlate.
struct FileOpResult {
    uint32_t fileId = 0;
    uint32_t part = 0;
    remoteflash::FileStatus status = remoteflash::FileStatus::Rejected;
};

struct FileKey {
    UploadOwner owner;
    uint32_t fileId = 0;
    bool operator==(const FileKey&) const = default;
};

struct FileKeyHash {
    size_t operator()(const FileKey& k) const noexcept {
        size_t h = std::hash<uint64_t>{}(k.owner.id);
        h ^= std::hash<uint32_t>{}(k.fileId) * 0x9e3779b97f4a7c15ull;
        // The two namespaces must not produce the same key.
        h ^= static_cast<size_t>(k.owner.bySession ? 0x9e3779b97f4a7c15ull : 0x100000001b3ull);
        return h;
    }
};

using IncomingFileMap = std::unordered_map<FileKey, IncomingFile, FileKeyHash>;

// v3 payloads including the ReliableApp tag: the shared protocol parsers
// read the whole message. The authorization check happens in the network
// thread before these calls. `owner` binds an upload to the identity that
// created it, so another client cannot collide with or resume somebody else's
// partial file.
FileOpResult handleFileMeta(IncomingFileMap& files, UploadOwner owner, std::span<const uint8_t> p);
// Same as handleFileMeta, but an existing upload of this owner/fileId is only
// resumed when size, chunk count, sanitized name and canonical target directory
// all match. A conflicting declaration is rejected without touching the
// existing record or its partial file.
FileOpResult handleFileMetaStrict(IncomingFileMap& files, UploadOwner owner, std::span<const uint8_t> p);
// Clipboard file pull: FileMeta carries kFileMetaFlagClipboard and the bytes
// land in host-controlled private staging (never the user's receive folder).
// The hash is optional for staging; when present it is verified. `stagingDir`
// is created if needed.
FileOpResult handleFileMetaStaged(IncomingFileMap& files, UploadOwner owner, std::span<const uint8_t> p,
                                  const std::filesystem::path& stagingDir);
FileOpResult handleFileChunk(IncomingFileMap& files, UploadOwner owner, std::span<const uint8_t> p);

// Advances/file-level hash verification of a completed upload by at most
// `budget` bytes. Returns false when the file needs no verification; otherwise
// sets `done` and `matched` only on the final step.
bool verifyIncomingFile(IncomingFile& file, size_t budget, bool& done, bool& matched);

// Persist incomplete/complete upload records for nonce-keyed clients across a
// host restart. Session-keyed (nonce-less) records are deliberately omitted.
bool saveIncomingFiles(const IncomingFileMap& files, const std::string& path);
bool loadIncomingFiles(IncomingFileMap& files, const std::string& path, uint64_t nowUs);

// Read-only preflight for a FileMeta before any admission request, handle
// creation or truncation. It validates the same fields and target directory
// as handleFileMeta and reports how many bytes this batch would still have to
// transfer (the declared quota amount). `ok=false` mirrors a rejection.
struct FileUploadPlan {
    bool ok = false;
    uint32_t fileId = 0;
    uint32_t chunkCount = 0;
    uint64_t fileSize = 0;
    uint64_t declared = 0;
    std::string name;       // sanitized wire name actually used on disk
    std::string targetDir;  // canonical target directory; empty = default receive dir
    uint8_t flags = 0;
    bool hasHash = false;
    std::array<uint8_t, remoteflash::kFileHashSize> hash{};
};
FileUploadPlan inspectFileMeta(const IncomingFileMap& files, UploadOwner owner, std::span<const uint8_t> p);

// Whether an existing upload record has exactly the validated metadata of a
// new FileMeta declaration (the contract admissions and chunks are bound to).
bool matchesFileUploadContract(const IncomingFile& file, const FileUploadPlan& plan);

// Remaining bytes described by `file`'s chunk bitmap (including empty files).
uint64_t incomingRemainingBytes(const IncomingFile& file);

// Cancels an upload of `owner`: the handle is closed and an incomplete
// partial file is removed. A finished file stays where it is.
void cancelIncomingFile(IncomingFileMap& files, UploadOwner owner, uint32_t fileId);

// Revocation: close every in-progress handle owned by `owner` and forget
// those entries, leaving other concurrent clients' uploads untouched.
void closeIncomingFiles(IncomingFileMap& files, UploadOwner owner);

// Session end: close handles owned by `owner` but keep incomplete /
// completed metadata for a short resume window. A later FileMeta with the same
// fileId, size, name and owner reopens the same file and continues from its
// bitmap.
void retireIncomingFiles(IncomingFileMap& files, UploadOwner owner, uint64_t nowUs);

// Packs IncomingFile::bitmap into the wire-order bytes used by FileResume.
std::vector<uint8_t> incomingFileBitmap(const IncomingFile& f);
