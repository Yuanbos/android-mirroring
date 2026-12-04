#include "MediaApi.h"

#include <cerrno>
#include <cstddef>
#include <cstring>
#include <mutex>
#include <new>
#include <vector>

extern "C" {
#include <libavcodec/avcodec.h>
#include <libavutil/hwcontext.h>
#include <libavutil/mem.h>
#include <libavutil/pixdesc.h>
#include <libswscale/swscale.h>
}

namespace {
constexpr int MaxDimension = 8192;
constexpr int MaxPacketBytes = 16 * 1024 * 1024;
constexpr uint32_t ValidPacketFlags = AM_PACKET_CONFIG | AM_PACKET_KEY_FRAME;
constexpr AVRational MicrosecondTimeBase{1, 1000000};
constexpr size_t MaxConfigurationBytes = 1024 * 1024;

std::mutex hardwareMutex;
AVBufferRef* sharedHardwareDevice = nullptr;
size_t hardwareUsers = 0;

AVBufferRef* acquire_hardware_device()
{
    std::scoped_lock lock(hardwareMutex);
    if (sharedHardwareDevice == nullptr &&
        av_hwdevice_ctx_create(&sharedHardwareDevice, AV_HWDEVICE_TYPE_D3D11VA,
                               nullptr, nullptr, 0) < 0) {
        av_buffer_unref(&sharedHardwareDevice);
        return nullptr;
    }

    auto* device = av_buffer_ref(sharedHardwareDevice);
    if (device != nullptr) {
        ++hardwareUsers;
    } else if (hardwareUsers == 0) {
        av_buffer_unref(&sharedHardwareDevice);
    }
    return device;
}

void release_hardware_device(AVBufferRef*& device)
{
    if (device != nullptr) {
        std::scoped_lock lock(hardwareMutex);
        av_buffer_unref(&device);
        if (--hardwareUsers == 0) {
            av_buffer_unref(&sharedHardwareDevice);
        }
    }
}
}

struct AmDecoder {
    std::mutex mutex;
    const AVCodec* implementation = nullptr;
    AVCodecContext* context = nullptr;
    AVBufferRef* hardwareDevice = nullptr;
    AVPixelFormat hardwareFormat = AV_PIX_FMT_NONE;
    AVPacket* packet = nullptr;
    AVPacket* initialKeyFrame = nullptr;
    AVFrame* decoded = nullptr;
    AVFrame* downloaded = nullptr;
    SwsContext* converter = nullptr;
    std::vector<uint8_t> configuration;
    bool collectingConfiguration = false;
    bool configurationPending = false;
    bool waitingForKeyFrame = false;
    bool producedFrame = false;
    bool packetsAfterInitialKeyFrame = false;

    ~AmDecoder()
    {
        sws_freeContext(converter);
        av_frame_free(&downloaded);
        av_frame_free(&decoded);
        av_packet_free(&initialKeyFrame);
        av_packet_free(&packet);
        avcodec_free_context(&context);
        release_hardware_device(hardwareDevice);
    }
};

static_assert(sizeof(void*) == 8);
static_assert(offsetof(AmVideoFrame, pts_us) == 24 && sizeof(AmVideoFrame) == 40);

namespace {
AVPixelFormat choose_pixel_format(AVCodecContext* context, const AVPixelFormat* formats)
{
    const auto hardwareFormat = static_cast<AmDecoder*>(context->opaque)->hardwareFormat;
    auto softwareFormat = AV_PIX_FMT_NONE;
    for (auto current = formats; *current != AV_PIX_FMT_NONE; ++current) {
        if (*current == hardwareFormat) {
            return *current;
        }
        const auto* descriptor = av_pix_fmt_desc_get(*current);
        if (softwareFormat == AV_PIX_FMT_NONE && descriptor != nullptr &&
            (descriptor->flags & AV_PIX_FMT_FLAG_HWACCEL) == 0) {
            softwareFormat = *current;
        }
    }
    return softwareFormat;
}

bool open_decoder(AmDecoder& decoder, bool useHardware)
{
    auto* context = avcodec_alloc_context3(decoder.implementation);
    if (context == nullptr) {
        return false;
    }

    context->pkt_timebase = MicrosecondTimeBase;
    context->flags |= AV_CODEC_FLAG_LOW_DELAY;
    context->max_pixels = static_cast<int64_t>(MaxDimension) * MaxDimension;

    // 画面墙同时运行多路解码，避免每一路都按整机核心数创建线程。
    context->thread_count = 1;
    if (useHardware) {
        context->hw_device_ctx = av_buffer_ref(decoder.hardwareDevice);
        if (context->hw_device_ctx == nullptr) {
            avcodec_free_context(&context);
            return false;
        }
        context->opaque = &decoder;
        context->get_format = choose_pixel_format;
    }

    if (avcodec_open2(context, decoder.implementation, nullptr) < 0) {
        avcodec_free_context(&context);
        return false;
    }

    decoder.context = context;
    return true;
}

bool try_hardware_decoder(AmDecoder& decoder)
{
    for (int index = 0; const auto* config = avcodec_get_hw_config(decoder.implementation, index); ++index) {
        if (config->device_type == AV_HWDEVICE_TYPE_D3D11VA &&
            (config->methods & AV_CODEC_HW_CONFIG_METHOD_HW_DEVICE_CTX) != 0) {
            decoder.hardwareFormat = config->pix_fmt;
            decoder.hardwareDevice = acquire_hardware_device();
            if (decoder.hardwareDevice != nullptr && open_decoder(decoder, true)) {
                return true;
            }
            release_hardware_device(decoder.hardwareDevice);
            break;
        }
    }
    return false;
}

bool fall_back_to_software(AmDecoder& decoder, bool replayInitialKeyFrame)
{
    av_frame_unref(decoder.downloaded);
    av_frame_unref(decoder.decoded);
    avcodec_free_context(&decoder.context);
    release_hardware_device(decoder.hardwareDevice);
    if (!open_decoder(decoder, false)) {
        return false;
    }

    // 解码器切换后从关键帧重新建立参考帧。启动阶段可重放已收到的首个关键帧。
    decoder.configurationPending = true;
    decoder.waitingForKeyFrame = true;
    if (replayInitialKeyFrame && decoder.initialKeyFrame->data != nullptr) {
        const int result = avcodec_send_packet(decoder.context, decoder.initialKeyFrame);
        if (result == 0 && !decoder.packetsAfterInitialKeyFrame) {
            decoder.configurationPending = false;
            decoder.waitingForKeyFrame = false;
        }
    }
    av_packet_unref(decoder.initialKeyFrame);
    return true;
}

int send_video_packet(AmDecoder& decoder, const uint8_t* data, int32_t length,
                      int64_t ptsUs, bool keyFrame)
{
    if (decoder.waitingForKeyFrame && !keyFrame) {
        return 0;
    }

    const size_t configurationBytes = decoder.configurationPending ? decoder.configuration.size() : 0;
    const int result = av_new_packet(decoder.packet, static_cast<int>(configurationBytes) + length);
    if (result < 0) {
        return result;
    }

    // scrcpy 独立发送 SPS/PPS，将其附在下一帧，避免把配置误作一帧解码。
    if (configurationBytes != 0) {
        std::memcpy(decoder.packet->data, decoder.configuration.data(), configurationBytes);
    }
    std::memcpy(decoder.packet->data + configurationBytes, data, static_cast<size_t>(length));
    decoder.packet->pts = ptsUs;
    decoder.packet->time_base = MicrosecondTimeBase;
    if (keyFrame) {
        decoder.packet->flags |= AV_PKT_FLAG_KEY;
    }

    const int sendResult = avcodec_send_packet(decoder.context, decoder.packet);
    if (sendResult == 0) {
        decoder.configurationPending = false;
        decoder.waitingForKeyFrame = false;
        if (decoder.hardwareDevice != nullptr && !decoder.producedFrame) {
            if (keyFrame) {
                av_packet_unref(decoder.initialKeyFrame);
                av_packet_ref(decoder.initialKeyFrame, decoder.packet);
                decoder.packetsAfterInitialKeyFrame = false;
            } else {
                decoder.packetsAfterInitialKeyFrame = true;
            }
        }
    }
    av_packet_unref(decoder.packet);
    return sendResult;
}

int colorspace_for_sws(AVColorSpace colorspace)
{
    switch (colorspace) {
        case AVCOL_SPC_BT709:
            return SWS_CS_ITU709;
        case AVCOL_SPC_SMPTE240M:
            return SWS_CS_SMPTE240M;
        case AVCOL_SPC_BT2020_NCL:
        case AVCOL_SPC_BT2020_CL:
            return SWS_CS_BT2020;
        default:
            return SWS_CS_DEFAULT;
    }
}

int32_t convert_frame(AmDecoder& decoder, const AVFrame* source,
                      bool isHardware, AmVideoFrame& frame)
{
    const int width = source->width;
    const int height = source->height;
    if (width <= 0 || height <= 0 || width > MaxDimension || height > MaxDimension) {
        return AM_MEDIA_CONVERSION_ERROR;
    }

    decoder.converter = sws_getCachedContext(
        decoder.converter, width, height, static_cast<AVPixelFormat>(source->format),
        width, height, AV_PIX_FMT_BGRA, SWS_FAST_BILINEAR, nullptr, nullptr, nullptr);
    if (decoder.converter == nullptr) {
        return AM_MEDIA_CONVERSION_ERROR;
    }

    const auto* coefficients = sws_getCoefficients(colorspace_for_sws(decoder.decoded->colorspace));
    const auto fullRange = decoder.decoded->color_range == AVCOL_RANGE_JPEG ? 1 : 0;
    sws_setColorspaceDetails(decoder.converter, coefficients, fullRange,
                             coefficients, 1, 0, 1 << 16, 1 << 16);

    const int stride = width * 4;
    const int dataSize = stride * height;
    auto* data = static_cast<uint8_t*>(av_malloc(static_cast<size_t>(dataSize) + AV_INPUT_BUFFER_PADDING_SIZE));
    if (data == nullptr) {
        return AM_MEDIA_OUT_OF_MEMORY;
    }

    uint8_t* planes[4] = {data, nullptr, nullptr, nullptr};
    const int strides[4] = {stride, 0, 0, 0};
    if (sws_scale(decoder.converter, source->data, source->linesize, 0, height, planes, strides) != height) {
        av_free(data);
        return AM_MEDIA_CONVERSION_ERROR;
    }

    const int64_t pts = decoder.decoded->pts != AV_NOPTS_VALUE
        ? decoder.decoded->pts : decoder.decoded->best_effort_timestamp;
    frame = AmVideoFrame{data, width, height, stride, dataSize, pts, isHardware ? 1 : 0};
    return AM_MEDIA_OK;
}
}

AmDecoder* __cdecl am_decoder_create(int32_t preferHardware)
{
    AmDecoder* decoder = nullptr;
    try {
        decoder = new AmDecoder();
        decoder->implementation = avcodec_find_decoder(AV_CODEC_ID_H264);
        decoder->packet = av_packet_alloc();
        decoder->initialKeyFrame = av_packet_alloc();
        decoder->decoded = av_frame_alloc();
        decoder->downloaded = av_frame_alloc();
        if (decoder->implementation != nullptr && decoder->packet != nullptr &&
            decoder->initialKeyFrame != nullptr && decoder->decoded != nullptr &&
            decoder->downloaded != nullptr &&
            ((preferHardware != 0 && try_hardware_decoder(*decoder)) || open_decoder(*decoder, false))) {
            return decoder;
        }
    } catch (...) {
        // C ABI 只返回状态，不向调用方传播 C++ 异常。
    }
    delete decoder;
    return nullptr;
}

void __cdecl am_decoder_destroy(AmDecoder* decoder)
{
    delete decoder;
}

int32_t __cdecl am_decoder_send_packet(AmDecoder* decoder, const uint8_t* data,
                                      int32_t length, int64_t ptsUs, uint32_t flags)
{
    if (decoder == nullptr || data == nullptr || length <= 0 || length > MaxPacketBytes ||
        (flags & ~ValidPacketFlags) != 0) {
        return AM_MEDIA_INVALID_ARGUMENT;
    }

    try {
        std::scoped_lock lock(decoder->mutex);
        if (decoder->context == nullptr) {
            return AM_MEDIA_DECODE_ERROR;
        }
        if ((flags & AM_PACKET_CONFIG) != 0) {
            if (!decoder->collectingConfiguration) {
                decoder->configuration.clear();
            }
            if (static_cast<size_t>(length) > MaxConfigurationBytes - decoder->configuration.size()) {
                decoder->configuration.clear();
                decoder->collectingConfiguration = false;
                decoder->configurationPending = false;
                return AM_MEDIA_INVALID_ARGUMENT;
            }
            decoder->configuration.insert(decoder->configuration.end(), data, data + length);
            decoder->collectingConfiguration = true;
            decoder->configurationPending = true;
            return AM_MEDIA_OK;
        }

        decoder->collectingConfiguration = false;
        const bool keyFrame = (flags & AM_PACKET_KEY_FRAME) != 0;
        int result = send_video_packet(*decoder, data, length, ptsUs, keyFrame);
        if (result < 0 && result != AVERROR(EAGAIN) && result != AVERROR(ENOMEM) &&
            decoder->hardwareDevice != nullptr) {
            if (!fall_back_to_software(*decoder, !keyFrame)) {
                return AM_MEDIA_DECODE_ERROR;
            }
            result = keyFrame ? send_video_packet(*decoder, data, length, ptsUs, true) : 0;
        }
        if (result == AVERROR(EAGAIN)) {
            return AM_MEDIA_DRAIN_FIRST;
        }
        if (result == AVERROR(ENOMEM)) {
            return AM_MEDIA_OUT_OF_MEMORY;
        }
        return result < 0 ? AM_MEDIA_DECODE_ERROR : AM_MEDIA_OK;
    } catch (const std::bad_alloc&) {
        return AM_MEDIA_OUT_OF_MEMORY;
    } catch (...) {
        return AM_MEDIA_DECODE_ERROR;
    }
}

int32_t __cdecl am_decoder_receive_frame(AmDecoder* decoder, AmVideoFrame* frame)
{
    if (frame == nullptr) {
        return AM_MEDIA_INVALID_ARGUMENT;
    }
    *frame = {};
    if (decoder == nullptr) {
        return AM_MEDIA_INVALID_ARGUMENT;
    }

    try {
        std::scoped_lock lock(decoder->mutex);
        if (decoder->context == nullptr) {
            return AM_MEDIA_DECODE_ERROR;
        }
        for (;;) {
            const int result = avcodec_receive_frame(decoder->context, decoder->decoded);
            if (result == AVERROR(EAGAIN) || result == AVERROR_EOF) {
                return AM_MEDIA_NEED_INPUT;
            }
            if (result == AVERROR(ENOMEM)) {
                return AM_MEDIA_OUT_OF_MEMORY;
            }
            if (result < 0) {
                if (decoder->hardwareDevice != nullptr && fall_back_to_software(*decoder, true)) {
                    continue;
                }
                return AM_MEDIA_DECODE_ERROR;
            }

            const bool isHardware = decoder->decoded->format == AV_PIX_FMT_D3D11;
            const AVFrame* source = decoder->decoded;
            if (isHardware) {
                av_frame_unref(decoder->downloaded);
                const int transferResult = av_hwframe_transfer_data(decoder->downloaded, decoder->decoded, 0);
                if (transferResult < 0) {
                    if (transferResult == AVERROR(ENOMEM)) {
                        return AM_MEDIA_OUT_OF_MEMORY;
                    }
                    if (decoder->hardwareDevice != nullptr && fall_back_to_software(*decoder, true)) {
                        continue;
                    }
                    return AM_MEDIA_CONVERSION_ERROR;
                }
                source = decoder->downloaded;
            }

            const auto status = convert_frame(*decoder, source, isHardware, *frame);
            if (status == AM_MEDIA_OK) {
                decoder->producedFrame = true;
                av_packet_unref(decoder->initialKeyFrame);
            }
            av_frame_unref(decoder->downloaded);
            av_frame_unref(decoder->decoded);
            return status;
        }
    } catch (...) {
        return AM_MEDIA_DECODE_ERROR;
    }
}

void __cdecl am_frame_release(AmVideoFrame* frame)
{
    if (frame != nullptr) {
        av_free(frame->data);
        *frame = {};
    }
}
