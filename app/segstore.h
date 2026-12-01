/* Segment store: per-track index of recorded segments on the SD card, crash recovery and retention.
 * Layout: <root>/<track>/<YYYYMMDDHH UTC>/<start_us>_<end_us>.ers (in progress: <start_us>.part). */
#ifndef EDGEREC_AXIS_SEGSTORE_H
#define EDGEREC_AXIS_SEGSTORE_H

#include <glib.h>

typedef struct {
    gint64 start_us; /* first record, UTC microseconds */
    gint64 end_us;   /* last record, UTC microseconds */
    guint64 bytes;
} SegInfo;

typedef struct {
    gboolean open;
    guint count;
    gint64 oldest_us;
    gint64 newest_us;
    guint64 bytes;
    guint64 disk_total;
    guint64 disk_free;
    guint64 deleted_total; /* all tracks, since start */
} StoreStats;

/* Opens (creating if needed) the store at root, recovers unfinished segments and indexes the rest. */
void segstore_open(const gchar* root);
void segstore_close(void);

/* Path for a new in-progress segment; NULL if the store is closed. */
gchar* segstore_part_path(guint track, gint64 start_us);
/* Renames a finished in-progress segment to its final name and indexes it. */
gboolean segstore_commit(guint track, const gchar* part_path, gint64 start_us, gint64 end_us, guint64 bytes);

/* Path of the segment that starts exactly at start_us; NULL if unknown. */
gchar* segstore_segment_path(guint track, gint64 start_us, SegInfo* out);
/* Path of the latest segment starting at or before t_us; NULL if none. */
gchar* segstore_segment_at(guint track, gint64 t_us, SegInfo* out);
/* Segments overlapping [from_us, to_us], oldest first, at most limit entries. Free with g_array_free. */
GArray* segstore_query(guint track, gint64 from_us, gint64 to_us, guint limit, gboolean* truncated);

void segstore_stats(guint track, StoreStats* out);
/* Adds what the track holds in each of count buckets of bucket_us, starting at from_us: bytes (a segment's bytes are
 * shared out by time) and, if seconds is not NULL, recorded time. Gaps of up to a second between segments count as
 * recorded (the last frame of a segment lasts until the next one starts). */
void segstore_histogram(guint track, gint64 from_us, gint64 bucket_us, guint count, gdouble* bytes, gdouble* seconds);
/* Deletes the oldest segments (all tracks, oldest first) while free space is low. Call periodically. */
void segstore_enforce_retention(void);

#endif
