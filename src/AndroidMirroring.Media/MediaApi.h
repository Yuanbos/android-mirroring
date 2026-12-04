#pragma once

#include <stdint.h>

#ifdef __cplusplus
#define AM_EXTERN_C extern "C"
#else
#define AM_EXTERN_C
#endif

#ifdef ANDROID_MIRRORING_MEDIA_EXPORTS
#define AM_API AM_EXTERN_C __declspec(dllexport)
#else
#define AM_API AM_EXTERN_C __declspec(dllimport)
#endif

typedef struct AmDecoder AmDecoder;

typedef struct AmVideoFrame {
    uint8_t* data;
    int32_t width;
    int32_t height;
    int32_t stride;
    int32_t data_size;
    int64_t pts_us;
    int32_t is_hardware;
} AmVideoFrame;

typedef enum AmMediaStatus {
    AM_MEDIA_OK = 0,
    AM_MEDIA_NEED_INPUT = 1,
    AM_MEDIA_DRAIN_FIRST = 2,
    AM_MEDIA_INVALID_ARGUMENT = -1,
    AM_MEDIA_OUT_OF_MEMORY = -2,
    AM_MEDIA_DECODE_ERROR = -3,
    AM_MEDIA_CONVERSION_ERROR = -4
} AmMediaStatus;

typedef enum AmPacketFlags {
    AM_PACKET_CONFIG = 1,
    AM_PACKET_KEY_FRAME = 2
} AmPacketFlags;

// 同一解码器的发送和接收内部串行化。释放句柄前由调用方确保没有进行中的调用。
AM_API AmDecoder* __cdecl am_decoder_create(int32_t prefer_hardware);
AM_API void __cdecl am_decoder_destroy(AmDecoder* decoder);

// 输入包在调用返回时可回收。收到 AM_MEDIA_DRAIN_FIRST 后先读取帧，再重试原包。
AM_API int32_t __cdecl am_decoder_send_packet(
    AmDecoder* decoder, const uint8_t* data, int32_t length, int64_t pts_us, uint32_t flags);

// 每帧独立持有 BGRA 内存，直到调用 am_frame_release。无帧时输出结构清零。
AM_API int32_t __cdecl am_decoder_receive_frame(AmDecoder* decoder, AmVideoFrame* frame);
AM_API void __cdecl am_frame_release(AmVideoFrame* frame);
