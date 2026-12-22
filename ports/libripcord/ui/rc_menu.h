/*
 * ripcord - a list of things a person can choose, in a form any front end can render.
 *
 * Holds what the list contains and which row is under the cursor; how it looks is the platform's. No
 * front end's types cross into here: a row has a label, a value, a note and whether it can be chosen.
 *
 * Rows are addressed by a caller-assigned `id`, not by index, because indices change when a list is
 * rebuilt.
 */
#ifndef RC_MENU_H
#define RC_MENU_H

#define RC_MENU_LABEL_MAX 40
#define RC_MENU_VALUE_MAX 40
#define RC_MENU_NOTE_MAX  80
#define RC_MENU_TAG_MAX   8
/* Room for a full home screen (eight paired consoles, four discovered, four commands) with headroom. */
#define RC_MENU_ITEMS_MAX 20

typedef struct {
    int  id;
    char label[RC_MENU_LABEL_MAX];
    char value[RC_MENU_VALUE_MAX];  /* the right-hand column; empty for a plain row */
    char note[RC_MENU_NOTE_MAX];    /* what this row is for, shown once wherever the front end puts it */

    /* A short badge, such as "PS5" or "PS4". Not part of the label; a front end may place or omit it. */
    char tag[RC_MENU_TAG_MAX];

    /* A row that cannot be chosen is still shown; the cursor skips it. */
    int  enabled;

    /* Left and right change this row's value in place instead of opening something. */
    int  adjustable;
} rc_menu_item;

typedef struct {
    char title[RC_MENU_LABEL_MAX];
    char subtitle[RC_MENU_NOTE_MAX];
    rc_menu_item item[RC_MENU_ITEMS_MAX];
    int  count;

    /* -1 when nothing can be chosen; a renderer must handle that. */
    int  selected;

    /* Bumped whenever something a viewer could notice changed, so a renderer redraws only then. */
    unsigned revision;
} rc_menu;

void rc_menu_reset(rc_menu *menu, const char *title, const char *subtitle);

/*
 * Appends a row and returns its index, or -1 if the menu is full or `menu` is NULL. `value` and `note`
 * may be NULL. New rows are enabled and not adjustable; the first enabled row becomes the selection.
 */
int rc_menu_add(rc_menu *menu, int id, const char *label, const char *value, const char *note);

void rc_menu_set_enabled(rc_menu *menu, int index, int enabled);
void rc_menu_set_adjustable(rc_menu *menu, int index, int adjustable);
void rc_menu_set_value(rc_menu *menu, int index, const char *value);
void rc_menu_set_tag(rc_menu *menu, int index, const char *tag);
void rc_menu_set_note(rc_menu *menu, int index, const char *note);

/*
 * Moves the cursor by `delta` rows, skipping disabled ones and wrapping. Returns 1 if it ended up
 * somewhere new. A menu where every row is disabled does not move.
 */
int rc_menu_move(rc_menu *menu, int delta);

/* The selected row's id, or -1 when nothing is selected. */
int rc_menu_selected_id(const rc_menu *menu);

/* NULL when nothing is selected. */
const rc_menu_item *rc_menu_selected(const rc_menu *menu);

/*
 * Puts the cursor on the row with this id, if it is there and enabled. Returns 1 if it moved there.
 * Use it to keep the selection when a list is rebuilt.
 */
int rc_menu_select_id(rc_menu *menu, int id);

#endif /* RC_MENU_H */
