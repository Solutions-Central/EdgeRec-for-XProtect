#include "writer.h"

#include <errno.h>
#include <glib/gstdio.h>
#include <stdio.h>
#include <syslog.h>
#include <unistd.h>

#include "common.h"
#include "segstore.h"

#define WRITE_BUF_SIZE (256 * 1024)

struct TrackWriter {
    GMutex lock;
    guint track;
    guint32 codec;
    gint64 rotate_us;
    guint16 width;
    guint16 height;
    guint32 fps_milli;
    gboolean storage;
    FILE* f;
    gchar* part;
    gint64 start;
    gint64 last;
    guint64 bytes;
    WriterStats st;
};

static void close_locked(TrackWriter* w);

TrackWriter* writer_new(guint track, guint32 codec, gint64 rotate_us) {
    TrackWriter* w = g_new0(TrackWriter, 1);
    g_mutex_init(&w->lock);
    w->track     = track;
    w->codec     = codec;
    w->rotate_us = rotate_us;
    return w;
}

static void header_locked(TrackWriter* w, gint64 start_us, guint8* out) {
    ErsHeader h = {
        .codec     = w->codec,
        .width     = w->width,
        .height    = w->height,
        .start_us  = start_us,
        .fps_milli = w->fps_milli,
    };
    ers_encode_header(&h, out);
}

void writer_header(TrackWriter* w, gint64 start_us, guint8* out) {
    g_mutex_lock(&w->lock);
    header_locked(w, start_us, out);
    g_mutex_unlock(&w->lock);
}

void writer_set_format(TrackWriter* w, guint32 codec, guint width, guint height, gdouble fps) {
    g_mutex_lock(&w->lock);
    guint16 wd = (guint16)width, ht = (guint16)height;
    guint32 fm = (guint32)(fps * 1000.0 + 0.5);
    if (w->codec != codec || w->width != wd || w->height != ht || w->fps_milli != fm)
        close_locked(w); /* a segment holds one format (its header describes every record) */
    w->codec     = codec;
    w->width     = wd;
    w->height    = ht;
    w->fps_milli = fm;
    g_mutex_unlock(&w->lock);
}

static void drop_current_locked(TrackWriter* w) {
    if (w->f)
        fclose(w->f);
    w->f = NULL;
    if (w->part)
        g_unlink(w->part);
    g_free(w->part);
    w->part = NULL;
    w->st.write_errors++;
}

static void close_locked(TrackWriter* w) {
    if (!w->f)
        return;
    gboolean ok = fflush(w->f) == 0 && fsync(fileno(w->f)) == 0;
    if (fclose(w->f) != 0)
        ok = FALSE;
    w->f = NULL;
    if (!ok) {
        syslog(LOG_WARNING, "%s: failed to finish %s: %s", track_name(w->track), w->part, g_strerror(errno));
        drop_current_locked(w);
        return;
    }
    /* If the store was closed meanwhile, the .part file stays and is recovered on the next open. */
    if (segstore_commit(w->track, w->part, w->start, w->last, w->bytes))
        w->st.segments++;
    g_free(w->part);
    w->part = NULL;
}

static gboolean open_locked(TrackWriter* w, gint64 ts) {
    gchar* path = segstore_part_path(w->track, ts);
    if (!path)
        return FALSE;
    FILE* f = fopen(path, "wb");
    if (!f) {
        syslog(LOG_WARNING, "%s: cannot create %s: %s", track_name(w->track), path, g_strerror(errno));
        g_free(path);
        w->st.write_errors++;
        return FALSE;
    }
    setvbuf(f, NULL, _IOFBF, WRITE_BUF_SIZE);
    guint8 hb[ERS_HEADER_SIZE];
    header_locked(w, ts, hb);
    w->f    = f;
    w->part = path;
    if (fwrite(hb, 1, ERS_HEADER_SIZE, f) != ERS_HEADER_SIZE) {
        drop_current_locked(w);
        return FALSE;
    }
    w->start = ts;
    w->last  = ts;
    w->bytes = ERS_HEADER_SIZE;
    return TRUE;
}

void writer_set_storage(TrackWriter* w, gboolean on) {
    g_mutex_lock(&w->lock);
    if (!on)
        close_locked(w);
    w->storage    = on;
    w->st.storage = on;
    g_mutex_unlock(&w->lock);
}

void writer_append(TrackWriter* w, gint64 ts_us, guint32 flags, const guint8* data, guint32 size) {
    gboolean key = (flags & ERS_FLAG_KEY) != 0;
    guint8 rb[ERS_RECORD_SIZE];

    g_mutex_lock(&w->lock);
    w->st.records++;
    w->st.last_us = ts_us;
    if (!w->storage || size == 0)
        goto out;
    if (w->f && ts_us < w->last) {
        syslog(LOG_WARNING,
               "%s: clock went back %" G_GINT64_FORMAT " us; starting a new segment",
               track_name(w->track),
               w->last - ts_us);
        close_locked(w);
    }
    if (w->f && key && ts_us - w->start >= w->rotate_us)
        close_locked(w);
    if (!w->f) {
        if (!key) {
            w->st.dropped_until_key++;
            goto out;
        }
        if (!open_locked(w, ts_us))
            goto out;
    }
    ers_encode_record(ts_us, size, flags, rb);
    if (fwrite(rb, 1, ERS_RECORD_SIZE, w->f) != ERS_RECORD_SIZE || fwrite(data, 1, size, w->f) != size) {
        syslog(LOG_WARNING, "%s: write failed: %s", track_name(w->track), g_strerror(errno));
        drop_current_locked(w);
        goto out;
    }
    w->last = ts_us;
    w->bytes += ERS_RECORD_SIZE + size;
    w->st.bytes += ERS_RECORD_SIZE + size;
out:
    g_mutex_unlock(&w->lock);
}

void writer_finish_segment(TrackWriter* w) {
    g_mutex_lock(&w->lock);
    close_locked(w);
    g_mutex_unlock(&w->lock);
}

gchar* writer_flush_part(TrackWriter* w) {
    gchar* path = NULL;
    g_mutex_lock(&w->lock);
    if (w->f && w->part && fflush(w->f) == 0)
        path = g_strdup(w->part);
    g_mutex_unlock(&w->lock);
    return path;
}

void writer_stats(TrackWriter* w, WriterStats* out) {
    g_mutex_lock(&w->lock);
    *out = w->st;
    g_mutex_unlock(&w->lock);
}

void writer_free(TrackWriter* w) {
    if (!w)
        return;
    g_mutex_lock(&w->lock);
    close_locked(w);
    g_mutex_unlock(&w->lock);
    g_mutex_clear(&w->lock);
    g_free(w);
}
