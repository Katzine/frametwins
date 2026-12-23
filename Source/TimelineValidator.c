// One file per isolated worker. Supply independent software evidence for a
// single hardware decoder. No paths from this process are used as cache keys.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <stdarg.h>
#include <libavformat/avformat.h>
#include <libavcodec/avcodec.h>
#include <libavfilter/avfilter.h>
#include <libavfilter/buffersink.h>
#include <libavfilter/buffersrc.h>
#include <libavutil/opt.h>

#define UTIL(X) X(avutil_version) X(av_log_set_callback) X(av_dict_set) X(av_dict_free) \
    X(av_frame_alloc) X(av_frame_unref) X(av_opt_set_int) X(av_rescale_q_rnd)
#define CODEC(X) X(avcodec_version) X(avcodec_find_decoder) X(avcodec_alloc_context3) \
    X(avcodec_parameters_to_context) X(avcodec_open2) X(av_packet_alloc) X(av_packet_unref) \
    X(avcodec_send_packet) X(avcodec_receive_frame)
#define FORMAT(X) X(avformat_version) X(avformat_open_input) X(avformat_find_stream_info) \
    X(avformat_close_input) X(av_read_frame)
#define FILTER(X) X(avfilter_version) X(avfilter_graph_alloc) X(avfilter_get_by_name) \
    X(avfilter_graph_create_filter) X(avfilter_link) X(avfilter_graph_config) \
    X(av_buffersrc_add_frame_flags) X(av_buffersrc_close) X(av_buffersink_get_frame)
#define DECLARE(name) static __typeof__(&name) p_##name;
UTIL(DECLARE) CODEC(DECLARE) FORMAT(DECLARE) FILTER(DECLARE)
#define WIDE_(x) L##x
#define WIDE(x) WIDE_(x)
#define STRING_(x) #x
#define STRING(x) STRING_(x)
#define DLL(name,major) L##name L"-" WIDE(STRING(major)) L".dll"
#define GET(name) if (!(*(FARPROC *)&p_##name = GetProcAddress(lib, #name))) return 0;

static HMODULE load_from(const wchar_t *dir, const wchar_t *name)
{
    wchar_t path[32768];
    if (swprintf_s(path, _countof(path), L"%s\\%s", dir, name) < 0) return NULL;
    return LoadLibraryExW(path, NULL, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
}

static int initialize(const wchar_t *dir)
{
    if (!SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32)) return 0;
    HMODULE lib = load_from(dir, DLL("avutil", LIBAVUTIL_VERSION_MAJOR));
    if (!lib) return 0;
    UTIL(GET)
    lib = load_from(dir, DLL("avcodec", LIBAVCODEC_VERSION_MAJOR));
    if (!lib) return 0;
    CODEC(GET)
    lib = load_from(dir, DLL("avformat", LIBAVFORMAT_VERSION_MAJOR));
    if (!lib) return 0;
    FORMAT(GET)
    lib = load_from(dir, DLL("avfilter", LIBAVFILTER_VERSION_MAJOR));
    if (!lib) return 0;
    FILTER(GET)
    return p_avutil_version() == LIBAVUTIL_VERSION_INT && p_avcodec_version() == LIBAVCODEC_VERSION_INT &&
        p_avformat_version() == LIBAVFORMAT_VERSION_INT && p_avfilter_version() == LIBAVFILTER_VERSION_INT;
}

static volatile LONG warned;
static void log_message(void *ctx, int level, const char *message, va_list args)
{
    if (level <= AV_LOG_WARNING) InterlockedExchange(&warned, 1);
}

#define RATE 4
#define LIMIT (7200 * RATE + 4)
#define LOOKAHEAD 128
#define MAX_QUEUED (32 * 1024 * 1024)
static const AVRational hz = { 1, RATE };
static AVStream *stream;
static AVCodecContext *cpu;
static AVFilterContext *source, *sink;
static AVFrame *frame, *scaled;
static int64_t latest[LIMIT], observed[LIMIT], previous = AV_NOPTS_VALUE;
static int expected, count;
static uint8_t rgb[LIMIT][288];

static int send_bytes(const void *data, DWORD size)
{
    DWORD sent;
    return WriteFile(GetStdHandle(STD_OUTPUT_HANDLE), data, size, &sent, NULL) && sent == size;
}

// Keep FFmpeg's nearest/away rounding. Absolute presentation times can
// differ from packet order and nominal frame rates need not be exact.
static int bucket(int64_t pts)
{
    if (pts < stream->start_time) return -1;
    int64_t b = p_av_rescale_q_rnd(pts - stream->start_time, stream->time_base, hz, AV_ROUND_NEAR_INF);
    return b >= 0 && b < LIMIT ? (int)b : -1;
}

static int graph(void)
{
    AVFilterGraph *g = p_avfilter_graph_alloc();
    if (!g || p_av_opt_set_int(g, "threads", 1, 0) < 0) return 0;
    char spec[256];
    snprintf(spec, sizeof spec, "width=%d:height=%d:pix_fmt=%d:time_base=%d/%d:sar=1/1:colorspace=%d:range=%d",
        frame->width, frame->height, frame->format, stream->time_base.num, stream->time_base.den,
        frame->colorspace, frame->color_range);
#if LIBAVFILTER_VERSION_MAJOR >= 12
    // FFmpeg 9 checks chroma position when a frame enters the filter graph.
    // Describe the decoded frame up front so genuine changes still trigger fallback.
    size_t used = strlen(spec);
    int extra = snprintf(spec + used, sizeof spec - used, ":chroma_location=%d", frame->chroma_location);
    if (extra < 0 || (size_t)extra >= sizeof spec - used) return 0;
#endif
    const char *names[] = {"buffer","setpts","fps","scale","format","buffersink"};
    const char *args[] = {spec,"PTS-STARTPTS","4","12:8:flags=area","rgb24",NULL};
    for (int i = 0; i < 6; ++i) {
        const AVFilter *type = p_avfilter_get_by_name(names[i]);
        AVFilterContext *next = NULL;
        if (!type || p_avfilter_graph_create_filter(&next, type, names[i], args[i], NULL, g) < 0) return 0;
        if (i && p_avfilter_link(sink, 0, next, 0) < 0) return 0;
        if (!i) source = next;
        sink = next;
    }
    return p_avfilter_graph_config(g, NULL) == 0;
}

static int collect(int final)
{
    for (;;) {
        int r = p_av_buffersink_get_frame(sink, scaled);
        if (r < 0) return r == (final ? AVERROR_EOF : AVERROR(EAGAIN));
        if (count >= expected || scaled->pts != count || scaled->width != 12 ||
            scaled->height != 8 || scaled->format != AV_PIX_FMT_RGB24 || scaled->linesize[0] < 36) return 0;
        for (int y = 0; y < 8; ++y)
            memcpy(rgb[count] + y * 36, scaled->data[0] + y * scaled->linesize[0], 36);
        ++count;
        p_av_frame_unref(scaled);
    }
}

static int decode(AVPacket *packet)
{
    // A later timestamp in the SAME rounded bucket supersedes this picture
    // in the fps filter. Ask the decoder to skip it only if it also proves
    // that no other picture references it. Never remove packets ourselves.
    cpu->skip_frame = AVDISCARD_DEFAULT;
    if (packet) {
        int b = bucket(packet->pts);
        if (b < 0) return 0;
        if (packet->pts > stream->start_time && packet->pts < latest[b])
            cpu->skip_frame = AVDISCARD_NONREF;
    }
    if (p_avcodec_send_packet(cpu, packet) < 0) return 0;
    for (;;) {
        int r = p_avcodec_receive_frame(cpu, frame);
        if (r < 0) return r == (packet ? AVERROR(EAGAIN) : AVERROR_EOF);
        int b = bucket(frame->pts);
        AVCodecParameters *cp = stream->codecpar;
        if (warned || b < 0 || frame->pts <= previous || frame->pts != frame->best_effort_timestamp ||
            frame->width != cp->width || frame->height != cp->height || frame->format != cp->format ||
            frame->decode_error_flags || (frame->flags & (AV_FRAME_FLAG_CORRUPT | AV_FRAME_FLAG_DISCARD | AV_FRAME_FLAG_INTERLACED)) ||
            frame->crop_left || frame->crop_right || frame->crop_top || frame->crop_bottom) return 0;
        if (!source && (frame->pts != stream->start_time || !graph())) return 0;
        observed[b] = previous = frame->pts;
        if (p_av_buffersrc_add_frame_flags(source, frame, 0) < 0 || !collect(0)) return 0;
    }
}

// A cheap profitability estimate only. Decoder reference semantics, not
// this NAL header inspection, determine which frames may actually be skipped.
static int disposable(const AVPacket *pkt, const AVCodecParameters *cp)
{
    int hevc = cp->codec_id == AV_CODEC_ID_HEVC;
    int off = hevc ? 21 : 4;
    if (cp->extradata_size <= off || cp->extradata[0] != 1) return 0;
    int length = 1 + (cp->extradata[off] & 3), pos = 0;
    while (pos < pkt->size - length) {
        unsigned n = 0;
        for (int j = 0; j < length; ++j) n = (n << 8) | pkt->data[pos++];
        if (!n || n > (unsigned)(pkt->size - pos)) return 0;
        unsigned h = pkt->data[pos];
        int type = hevc ? ((h >> 1) & 63) : (h & 31);
        if (hevc && type < 32) return type <= 8 && !(type & 1);
        if (!hevc && type >= 1 && type <= 5) return !(h & 96);
        pos += n;
    }
    return 0;
}

static int analyze(AVFormatContext *ctx)
{
    const char *name = ctx->iformat->name;
    if (strcmp(name, "mov,mp4,m4a,3gp,3g2,mj2") && strcmp(name, "matroska,webm")) return 0;
    for (unsigned i = 0; i < ctx->nb_streams; ++i) {
        AVStream *s = ctx->streams[i];
        if (s->codecpar->codec_type != AVMEDIA_TYPE_VIDEO) continue;
        if (stream || (s->disposition & AV_DISPOSITION_ATTACHED_PIC)) return 0;
        stream = s;
    }
    if (!stream || stream->start_time < 0 || stream->duration <= 0 ||
        stream->duration >= INT64_MAX - stream->start_time ||
        stream->time_base.num <= 0 || stream->time_base.den <= 0) return 0;
    AVCodecParameters *cp = stream->codecpar;
    if ((cp->codec_id != AV_CODEC_ID_H264 && cp->codec_id != AV_CODEC_ID_HEVC) ||
        (cp->format != AV_PIX_FMT_YUV420P && !(cp->codec_id == AV_CODEC_ID_HEVC && cp->format == AV_PIX_FMT_YUV420P10LE)) ||
        cp->width < 128 || cp->height < 128 || cp->width > 3840 || cp->height > 3840 ||
        (cp->width | cp->height) & 1 || cp->nb_coded_side_data ||
        (cp->color_range != AVCOL_RANGE_UNSPECIFIED && cp->color_range != AVCOL_RANGE_MPEG)) return 0;
    expected = bucket(stream->start_time + stream->duration);
    if (expected < 3 * RATE) return 0;
    for (int i = 0; i < LIMIT; i++) latest[i] = observed[i] = AV_NOPTS_VALUE;
    AVPacket *queue[LOOKAHEAD];
    for (int i = 0; i < LOOKAHEAD; ++i) if (!(queue[i] = p_av_packet_alloc())) return 0;
    const AVCodec *codec = p_avcodec_find_decoder(cp->codec_id);
    if (!codec || !(cpu = p_avcodec_alloc_context3(codec)) || p_avcodec_parameters_to_context(cpu, cp) < 0) return 0;
    cpu->thread_count = 2;
    cpu->pkt_timebase = stream->time_base;
    cpu->err_recognition |= AV_EF_EXPLODE;
    if (p_avcodec_open2(cpu, codec, NULL) < 0 || !(frame = p_av_frame_alloc()) ||
        !(scaled = p_av_frame_alloc())) return 0;

    // Delay the hardware launch until there is useful work to avoid. Reuse
    // the same bounded lookahead for every packet, even with B-frame reordering.
    int head = 0, pending = 0, bytes = 0, started = 0;
    for (;;) {
        AVPacket *p = queue[(head + pending) % LOOKAHEAD];
        int rc = p_av_read_frame(ctx, p);
        if (rc < 0) {
            if (rc != AVERROR_EOF || !started || (ctx->pb && ctx->pb->error)) return 0;
            break;
        }
        if (p->stream_index != stream->index) { p_av_packet_unref(p); continue; }
        int b = bucket(p->pts);
        if (warned || b < 0 || b > expected || p->size <= 0 || p->size > MAX_QUEUED - bytes ||
            p->pts >= stream->start_time + stream->duration || p->side_data_elems ||
            (p->flags & (AV_PKT_FLAG_CORRUPT | AV_PKT_FLAG_DISCARD))) return 0;
        if (p->pts > latest[b]) latest[b] = p->pts;
        bytes += p->size;
        if (++pending < LOOKAHEAD) continue;
        if (!started) {
            int saved = 0;
            for (int i = 0; i < LOOKAHEAD; ++i) {
                AVPacket *q = queue[i];
                if (q->pts > stream->start_time && q->pts < latest[bucket(q->pts)] && disposable(q, cp)) ++saved;
            }
            if (saved * 5 < LOOKAHEAD || !send_bytes("V", 1)) return 0;
            started = 1;
        }
        p = queue[head];
        if (!decode(p)) return 0;
        bytes -= p->size;
        p_av_packet_unref(p);
        head = (head + 1) % LOOKAHEAD;
        --pending;
    }
    while (pending-- > 0) {
        if (!decode(queue[head])) return 0;
        p_av_packet_unref(queue[head]);
        head = (head + 1) % LOOKAHEAD;
    }
    if (!decode(NULL) || warned || !source) return 0;
    // Confirm a decoded winner in every populated bucket, including the tail.
    // Missing time intervals, corrupt pictures and discontinuities go to CPU.
    for (int i = 0; i <= expected; ++i)
        if (observed[i] != latest[i] || (i < expected && latest[i] == AV_NOPTS_VALUE)) return 0;
    return p_av_buffersrc_close(source, stream->start_time + stream->duration, 0) == 0 &&
        collect(1) && count == expected && !warned;
}

int wmain(int argc, wchar_t **argv)
{
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX);
    if (argc != 3 || !initialize(argv[1])) return 2;
    p_av_log_set_callback(log_message);
    static char path[131073];
    if (!WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, argv[2], -1, path, sizeof path, NULL, NULL)) return 2;
    AVDictionary *opts = NULL;
    AVFormatContext *ctx = NULL;
    // The worker processes one clip and exits. Any rejected plan, diagnostic,
    // partial response or worker exit is a request for the regular CPU path.
    int ok = p_av_dict_set(&opts, "protocol_whitelist", "file,pipe", 0) == 0 &&
        p_avformat_open_input(&ctx, path, NULL, &opts) == 0 && p_avformat_find_stream_info(ctx, NULL) >= 0 &&
        analyze(ctx);
    p_av_dict_free(&opts);
    if (ctx) p_avformat_close_input(&ctx);
    return ok && !warned && send_bytes(rgb, count * sizeof rgb[0]) ? 0 : 1;
}
