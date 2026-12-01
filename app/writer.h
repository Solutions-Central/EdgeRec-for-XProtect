/* Track writer: appends records to the current segment of one track and rotates segments. Thread-safe. */
#ifndef EDGEREC_AXIS_WRITER_H
#define EDGEREC_AXIS_WRITER_H

#include <glib.h>

typedef struct TrackWriter TrackWriter;

typedef struct {
    gboolean storage;
    guint64 records;           /* records offered (recorded or not) */
    guint64 bytes;             /* bytes written to disk */
    guint64 segments;          /* segments committed */
    guint64 write_errors;
    guint64 dropped_until_key; /* records skipped while waiting for a keyframe */
    gint64 last_us;            /* timestamp of the latest record offered */
} WriterStats;

/* rotate_us: a new segment starts at the first keyframe at least this long after the segment start. */
TrackWriter* writer_new(guint track, guint32 codec, gint64 rotate_us);
void writer_free(TrackWriter* w);
void writer_set_format(TrackWriter* w, guint32 codec, guint width, guint height, gdouble fps);
/* Storage off closes and commits the current segment. */
void writer_set_storage(TrackWriter* w, gboolean on);
void writer_append(TrackWriter* w, gint64 ts_us, guint32 flags, const guint8* data, guint32 size);
/* Closes and commits the current segment (recording paused); the next keyframe starts a new one. */
void writer_finish_segment(TrackWriter* w);
/* Flushes the segment being written and returns a copy of its path (NULL when none is open), so a reader can see
 * records that are not in the store yet. The file may be renamed into the store at any moment. Free with g_free. */
gchar* writer_flush_part(TrackWriter* w);
/* Segment-format header for this track (used for live streams with start_us = 0). */
void writer_header(TrackWriter* w, gint64 start_us, guint8* out);
void writer_stats(TrackWriter* w, WriterStats* out);

#endif
