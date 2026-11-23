#include "video.h"

#include <string.h>
#include <syslog.h>

#include "common.h"
#include "tracks.h"
#include "vdo-error.h"
#include "vdo-map.h"
#include "vdo-stream.h"
#include "vdo-types.h"

static VdoStream* stream    = NULL;
static GThread* thread      = NULL;
static gint running         = 0;
static gint failed          = 0;
static GMainLoop* main_loop = NULL;
static VideoConfig config;

static GMutex stats_lock;
static VideoStats stats;
static gint64 window_start = 0;
static guint64 window_bytes = 0;

static VdoStream* create_stream(gboolean with_rate_settings, GError** error) {
    VdoMap* settings = vdo_map_new();
    vdo_map_set_uint32(settings, "format", VDO_FORMAT_H264);
    VdoPair32u resolution = {.w = config.width, .h = config.height};
    vdo_map_set_pair32u(settings, "resolution", resolution);
    vdo_map_set_boolean(settings, "frame.chunks", TRUE);
    if (with_rate_settings) {
        vdo_map_set_double(settings, "framerate", config.fps);
        /* Fixed GOP so a keyframe arrives on schedule and segments can be cut there. */
        vdo_map_set_uint32(settings, "gop_length", config.gop);
        vdo_map_set_uint32(settings, "zip.gop_mode", 0);
    }
    VdoStream* s = vdo_stream_new(settings, NULL, error);
    g_object_unref(settings);
    return s;
}

static LiveFrame* copy_frame(VdoFrame* frame) {
    VdoFrameType type = vdo_frame_get_frame_type(frame);
    gboolean key      = type == VDO_FRAME_TYPE_H264_IDR || type == VDO_FRAME_TYPE_H264_I ||
                   type == VDO_FRAME_TYPE_H265_IDR || type == VDO_FRAME_TYPE_H265_I;
    gsize size = vdo_frame_get_size(frame);
    if (size == 0 || size > ERS_MAX_FRAME)
        return NULL;
    guint64 utc_us     = vdo_frame_get_utc_timestamp(frame);
    LiveFrame* f       = live_frame_new((gint64)utc_us, key ? ERS_FLAG_KEY : 0u, (guint32)size);
    gboolean contiguous = vdo_buffer_is_contiguous(frame);
    gsize off          = 0;
    for (;;) {
        GError* error = NULL;
        VdoChunk chunk = vdo_frame_take_chunk(frame, &error);
        if (chunk.type == VDO_CHUNK_ERROR || off + chunk.size > size) {
            g_clear_error(&error);
            live_frame_unref(f);
            return NULL;
        }
        if (chunk.size == 0)
            break;
        memcpy(f->data + off, chunk.data, chunk.size);
        off += chunk.size;
        if (contiguous)
            break;
    }
    f->size = (guint32)off;
    return f;
}

static void account(const LiveFrame* f) {
    gint64 now = g_get_monotonic_time();
    g_mutex_lock(&stats_lock);
    stats.frames++;
    if (f->flags & ERS_FLAG_KEY)
        stats.keyframes++;
    if (window_start == 0)
        window_start = now;
    window_bytes += f->size;
    if (now - window_start >= 2 * G_USEC_PER_SEC) {
        guint64 elapsed   = (guint64)(now - window_start);
        stats.bitrate_bps = (guint32)(window_bytes * 8u * G_USEC_PER_SEC / elapsed);
        window_start      = now;
        window_bytes      = 0;
    }
    g_mutex_unlock(&stats_lock);
}

static gpointer capture_thread(gpointer data) {
    (void)data;
    TrackWriter* writer = track_writer(TRACK_VIDEO);
    LiveRing* ring      = track_ring(TRACK_VIDEO);
    while (g_atomic_int_get(&running)) {
        GError* error     = NULL;
        VdoBuffer* buffer = vdo_stream_get_buffer(stream, &error);
        if (!buffer) {
            if (g_error_matches(error, VDO_ERROR, VDO_ERROR_NO_DATA)) {
                g_clear_error(&error);
                continue;
            }
            if (g_atomic_int_get(&running)) {
                syslog(LOG_ERR, "Video capture stopped: %s", error ? error->message : "unknown error");
                g_atomic_int_set(&failed, 1);
                g_main_loop_quit(main_loop);
            }
            g_clear_error(&error);
            break;
        }
        LiveFrame* f = copy_frame(vdo_buffer_get_frame(buffer));
        if (!vdo_stream_buffer_unref(stream, &buffer, &error))
            g_clear_error(&error);
        if (!f)
            continue;
        account(f);
        writer_append(writer, f->ts_us, f->flags, f->data, f->size);
        live_ring_push(ring, f);
    }
    return NULL;
}

gboolean video_start(const VideoConfig* cfg, GMainLoop* loop) {
    GError* error = NULL;
    config        = *cfg;
    main_loop     = loop;

    stream = create_stream(TRUE, &error);
    if (!stream) {
        syslog(LOG_WARNING,
               "Video stream with rate settings refused (%s); using camera defaults",
               error ? error->message : "unknown error");
        g_clear_error(&error);
        stream = create_stream(FALSE, &error);
    }
    if (!stream) {
        syslog(LOG_ERR, "Cannot create video stream: %s", error ? error->message : "unknown error");
        g_clear_error(&error);
        return FALSE;
    }
    VdoMap* info = vdo_stream_get_info(stream, &error);
    g_mutex_lock(&stats_lock);
    stats.codec = ERS_CODEC_H264;
    if (info) {
        stats.width  = vdo_map_get_uint32(info, "width", 0);
        stats.height = vdo_map_get_uint32(info, "height", 0);
        stats.fps    = vdo_map_get_double(info, "framerate", 0.0);
        g_object_unref(info);
    } else {
        g_clear_error(&error);
    }
    writer_set_format(track_writer(TRACK_VIDEO), stats.width, stats.height, stats.fps);
    syslog(LOG_INFO, "Video: H.264 %ux%u at %.2f fps, keyframe every %u frames", stats.width, stats.height, stats.fps, config.gop);
    g_mutex_unlock(&stats_lock);

    if (!vdo_stream_start(stream, &error)) {
        syslog(LOG_ERR, "Cannot start video stream: %s", error ? error->message : "unknown error");
        g_clear_error(&error);
        g_object_unref(stream);
        stream = NULL;
        return FALSE;
    }
    g_atomic_int_set(&running, 1);
    thread = g_thread_new("video", capture_thread, NULL);
    return TRUE;
}

void video_stop(void) {
    g_atomic_int_set(&running, 0);
    if (thread) {
        g_thread_join(thread);
        thread = NULL;
    }
    if (stream) {
        g_object_unref(stream);
        stream = NULL;
    }
}

gboolean video_failed(void) {
    return g_atomic_int_get(&failed) != 0;
}

void video_stats(VideoStats* out) {
    g_mutex_lock(&stats_lock);
    *out = stats;
    g_mutex_unlock(&stats_lock);
}
