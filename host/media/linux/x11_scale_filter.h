#pragma once

extern "C" {
#include <libswscale/swscale.h>
}

namespace remoteflash::media {

constexpr int x11ScaleFilter(int srcW, int srcH, int dstW, int dstH) {
    return dstW < srcW || dstH < srcH ? SWS_AREA : SWS_POINT;
}

}  // namespace remoteflash::media
