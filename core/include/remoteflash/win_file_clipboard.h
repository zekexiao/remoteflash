#pragma once

// Windows OLE file clipboard bridge shared by the host and the Avalonia
// desktop client. It reads CF_HDROP (including bounded recursive folders) for
// local copies, publishes FileGroupDescriptorW plus delayed FileContents as an
// IDataObject so Explorer pastes files without waiting until paste time, and
// lets the owning process pull content through its existing session transfer
// path only when the shell actually asks for a file stream.

#include <cstdint>
#include <memory>
#include <string>
#include <vector>

#include "remoteflash/os.h"
#include "remoteflash/protocol.h"

#ifdef RF_OS_WINDOWS
struct IDataObject;
#endif

namespace remoteflash {

// Source of file bytes for a published clipboard file list. acquire() is
// called on the clipboard/COM thread when the paste target opens a file
// stream; it may block until the session transferred the file into a local
// staging path.
class ClipFileContentSource {
public:
    virtual ~ClipFileContentSource() = default;
    virtual bool authorized() const = 0;
    virtual bool acquire(uint32_t index, std::string& localPathUtf8) = 0;
};

struct WinClipboardFileSnapshot {
    std::vector<ClipFileDesc> descriptors;
    // Same size as descriptors; UTF-8 native absolute paths for file entries,
    // empty for directory entries.
    std::vector<std::string> paths;
    uint64_t sequence = 0;  // Windows clipboard sequence number of this snapshot
};

#ifdef RF_OS_WINDOWS

// True when this thread was initialized for OLE clipboard use (reference
// counted per thread by the caller). Pair every success with uninitialize.
bool winClipboardOleInitialize();
void winClipboardOleUninitialize();

// Parses an HDROP handle into descriptors and absolute local paths. Folder
// entries are expanded recursively with bounded depth/count; symlinks and
// reparse points are skipped. Returns false (with error) when the drop is
// empty, has invalid names, or exceeds the protocol bounds.
bool winClipboardParseFileDrop(void* hDrop, WinClipboardFileSnapshot& out, std::string& error);

// Opens the current Windows clipboard and reads CF_HDROP. Returns false when
// the clipboard has no file drop; error is only set when files were present
// but could not be represented.
bool winClipboardReadLocalFiles(WinClipboardFileSnapshot& out, std::string& error);

// Replaces the Windows clipboard with a delayed file object. The descriptor
// names are relative paths; directories carry no content stream.
bool winClipboardPublishFiles(const std::vector<ClipFileDesc>& descriptors,
                              std::shared_ptr<ClipFileContentSource> source, std::string& error);

// Builds the same delayed file IDataObject without touching the system
// clipboard (regression tests and inspection). The caller owns the returned
// reference and must call Release().
IDataObject* winClipboardCreateFileDataObject(const std::vector<ClipFileDesc>& descriptors,
                                              std::shared_ptr<ClipFileContentSource> source);

// Clears the clipboard if it still holds the file object published by this
// process (session end / authorization revocation).
void winClipboardClearFilesIfOwned();

// Rich text clipboard helpers (Windows "HTML Format" CF_HTML + Unicode text).
// html is UTF-8. Encode produces the full CF_HTML HGLOBAL payload; the plain
// Unicode mirror is written separately by winClipboardWriteHtml.
std::string winClipboardEncodeHtml(std::string_view html);
bool winClipboardDecodeHtml(std::string_view raw, std::string& html);
bool winClipboardWriteHtml(std::string_view plain, std::string_view html, std::string& error);
// Opens the clipboard and reads HTML Format + plain text when present.
bool winClipboardReadLocalHtml(std::string& plain, std::string& html);

// Removes our file object regardless of whether it is current (cleanup on
// shutdown); does not touch another application's clipboard contents.
void winClipboardReleaseOwnedFiles();

#endif

}  // namespace remoteflash
