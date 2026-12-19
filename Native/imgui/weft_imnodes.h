/*
 * Our C API over imnodes (ThirdParty/imnodes): a node editor drawn with Dear ImGui (nodes with titles and pins, links, selection, a minimap), for the editor's render graph view and the graph editors
 * to come. imnodes is C++; this is plain functions over it, in the same shared library as Dear ImGui (cimgui), acting on ImGui's current context: make it current, create an imnodes context
 * (anodes_create_context) and make that current too.
 *
 * Ids are the caller's integers: nodes, pins (attributes) and links each have their own (an attribute id is unique among attributes, a link's among links). The calls nest like imnodes':
 *   anodes_begin_node_editor
 *     anodes_begin_node(id)
 *       anodes_begin_node_title_bar ... anodes_end_node_title_bar    (ImGui widgets inside draw the title)
 *       anodes_begin_input_attribute(id, shape) ... anodes_end_input_attribute
 *       anodes_begin_output_attribute(id, shape) ... anodes_end_output_attribute
 *     anodes_end_node
 *     anodes_link(id, startAttribute, endAttribute)
 *     anodes_minimap(...)
 *   anodes_end_node_editor
 * Questions about what the player did (links made, selection) are asked after anodes_end_node_editor. None of it throws.
 */
#ifndef WEFT_IMNODES_H
#define WEFT_IMNODES_H

#include <stdbool.h>
#include <stdint.h>

#ifndef WEFT_IMNODES_API
#define WEFT_IMNODES_API
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef struct AnodesContext AnodesContext;
typedef struct AnodesEditor AnodesEditor;

/** The shape of a pin (ImNodesPinShape). */
typedef enum AnodesPinShape
{
    ANODES_PIN_CIRCLE = 0,
    ANODES_PIN_CIRCLE_FILLED = 1,
    ANODES_PIN_TRIANGLE = 2,
    ANODES_PIN_TRIANGLE_FILLED = 3,
    ANODES_PIN_QUAD = 4,
    ANODES_PIN_QUAD_FILLED = 5,
} AnodesPinShape;

/** Where the minimap goes (ImNodesMiniMapLocation). */
typedef enum AnodesMiniMapLocation
{
    ANODES_MINIMAP_BOTTOM_LEFT = 0,
    ANODES_MINIMAP_BOTTOM_RIGHT = 1,
    ANODES_MINIMAP_TOP_LEFT = 2,
    ANODES_MINIMAP_TOP_RIGHT = 3,
} AnodesMiniMapLocation;

/** The colors of the editor (ImNodesCol) that anodes_push_color_style takes; ABGR like ImGui's ImU32. */
typedef enum AnodesColor
{
    ANODES_COL_NODE_BACKGROUND = 0,
    ANODES_COL_NODE_BACKGROUND_HOVERED = 1,
    ANODES_COL_NODE_BACKGROUND_SELECTED = 2,
    ANODES_COL_NODE_OUTLINE = 3,
    ANODES_COL_TITLE_BAR = 4,
    ANODES_COL_TITLE_BAR_HOVERED = 5,
    ANODES_COL_TITLE_BAR_SELECTED = 6,
    ANODES_COL_LINK = 7,
    ANODES_COL_LINK_HOVERED = 8,
    ANODES_COL_LINK_SELECTED = 9,
    ANODES_COL_PIN = 10,
    ANODES_COL_PIN_HOVERED = 11,
    ANODES_COL_BOX_SELECTOR = 12,
    ANODES_COL_BOX_SELECTOR_OUTLINE = 13,
    ANODES_COL_GRID_BACKGROUND = 14,
    ANODES_COL_GRID_LINE = 15,
    ANODES_COL_GRID_LINE_PRIMARY = 16,
} AnodesColor;

/** The numbers of the editor's style (ImNodesStyleVar) that anodes_push_style_var_float and anodes_push_style_var_vec2 take: a float (rounding, thickness, radius) or a pair (the padding of a node). */
typedef enum AnodesStyleVar
{
    ANODES_STYLE_GRID_SPACING = 0,
    ANODES_STYLE_NODE_CORNER_ROUNDING = 1,
    ANODES_STYLE_NODE_PADDING = 2,
    ANODES_STYLE_NODE_BORDER_THICKNESS = 3,
    ANODES_STYLE_LINK_THICKNESS = 4,
    ANODES_STYLE_LINK_LINE_SEGMENTS_PER_LENGTH = 5,
    ANODES_STYLE_LINK_HOVER_DISTANCE = 6,
    ANODES_STYLE_PIN_CIRCLE_RADIUS = 7,
    ANODES_STYLE_PIN_QUAD_SIDE_LENGTH = 8,
    ANODES_STYLE_PIN_TRIANGLE_SIDE_LENGTH = 9,
    ANODES_STYLE_PIN_LINE_THICKNESS = 10,
    ANODES_STYLE_PIN_HOVER_RADIUS = 11,
    ANODES_STYLE_PIN_OFFSET = 12,
} AnodesStyleVar;

/* ---- Contexts ---- */

/** Creates an imnodes context (ImGui's context must exist and be current) and makes it current. */
WEFT_IMNODES_API AnodesContext* anodes_create_context(void);
/** Destroys a context (NULL: the current one). */
WEFT_IMNODES_API void anodes_destroy_context(AnodesContext* context);
WEFT_IMNODES_API void anodes_set_current_context(AnodesContext* context);

/** An editor holds the panning, the node positions and the selection of one node editor; the default context has one. More are for several editors in one frame. */
WEFT_IMNODES_API AnodesEditor* anodes_editor_create(void);
WEFT_IMNODES_API void anodes_editor_free(AnodesEditor* editor);
WEFT_IMNODES_API void anodes_editor_set(AnodesEditor* editor);
/** The editor that is current: what a panel that sets its own gives back when it is done, so that the panels that use the default one (the render graph) are not drawn into it. */
WEFT_IMNODES_API AnodesEditor* anodes_editor_get(void);
WEFT_IMNODES_API void anodes_editor_reset_panning(float x, float y);

WEFT_IMNODES_API void anodes_style_colors_dark(void);
WEFT_IMNODES_API void anodes_style_colors_light(void);
WEFT_IMNODES_API void anodes_push_color_style(int32_t color, uint32_t abgr);
WEFT_IMNODES_API void anodes_pop_color_style(void);
/** Sets a style number for what is drawn until the matching pop (a node takes the ones in force when it begins). */
WEFT_IMNODES_API void anodes_push_style_var_float(int32_t var, float value);
WEFT_IMNODES_API void anodes_push_style_var_vec2(int32_t var, float x, float y);
WEFT_IMNODES_API void anodes_pop_style_var(int32_t count);

/* ---- The editor and its nodes ---- */

WEFT_IMNODES_API void anodes_begin_node_editor(void);
WEFT_IMNODES_API void anodes_end_node_editor(void);
WEFT_IMNODES_API void anodes_minimap(float sizeFraction, int32_t location);

WEFT_IMNODES_API void anodes_begin_node(int32_t id);
WEFT_IMNODES_API void anodes_end_node(void);
WEFT_IMNODES_API void anodes_begin_node_title_bar(void);
WEFT_IMNODES_API void anodes_end_node_title_bar(void);
WEFT_IMNODES_API void anodes_begin_input_attribute(int32_t id, int32_t shape);
WEFT_IMNODES_API void anodes_end_input_attribute(void);
WEFT_IMNODES_API void anodes_begin_output_attribute(int32_t id, int32_t shape);
WEFT_IMNODES_API void anodes_end_output_attribute(void);
/** A line of the node that is no pin (an ImGui widget the node holds). */
WEFT_IMNODES_API void anodes_begin_static_attribute(int32_t id);
WEFT_IMNODES_API void anodes_end_static_attribute(void);
WEFT_IMNODES_API void anodes_link(int32_t id, int32_t startAttribute, int32_t endAttribute);

/* ---- Positions: in the editor's space (panning applied), the grid's space (what is saved) or the screen's. A node that has no position yet is placed when it is first drawn. ---- */

WEFT_IMNODES_API void anodes_set_node_editor_space_pos(int32_t node, float x, float y);
WEFT_IMNODES_API void anodes_set_node_grid_space_pos(int32_t node, float x, float y);
WEFT_IMNODES_API void anodes_set_node_screen_space_pos(int32_t node, float x, float y);
WEFT_IMNODES_API void anodes_get_node_editor_space_pos(int32_t node, float* x, float* y);
WEFT_IMNODES_API void anodes_get_node_grid_space_pos(int32_t node, float* x, float* y);
WEFT_IMNODES_API void anodes_get_node_screen_space_pos(int32_t node, float* x, float* y);
WEFT_IMNODES_API void anodes_get_node_dimensions(int32_t node, float* width, float* height);
WEFT_IMNODES_API void anodes_set_node_draggable(int32_t node, bool draggable);
WEFT_IMNODES_API void anodes_snap_node_to_grid(int32_t node);
/** How far the canvas is panned: a point at (x, y) in the grid's space is at (x + panX, y + panY) from the canvas's top left corner on the screen. */
WEFT_IMNODES_API void anodes_get_panning(float* x, float* y);

/* ---- What the player did, after anodes_end_node_editor ---- */

WEFT_IMNODES_API bool anodes_is_editor_hovered(void);
WEFT_IMNODES_API bool anodes_is_node_hovered(int32_t* node);
WEFT_IMNODES_API bool anodes_is_link_hovered(int32_t* link);
WEFT_IMNODES_API bool anodes_is_pin_hovered(int32_t* attribute);
/** A link was made by dragging from one pin to another: the two attributes. */
WEFT_IMNODES_API bool anodes_is_link_created(int32_t* startAttribute, int32_t* endAttribute);
/** A link was detached from a pin: its id. */
WEFT_IMNODES_API bool anodes_is_link_destroyed(int32_t* link);
/** A link is being dragged from a pin, as of this frame: the pin's attribute. */
WEFT_IMNODES_API bool anodes_is_link_started(int32_t* startAttribute);
/** A link that was being dragged was let go of over no pin (the canvas, or a node): the attribute it started at. A link torn off an input pin that had one counts when `includingDetached`. */
WEFT_IMNODES_API bool anodes_is_link_dropped(int32_t* startAttribute, bool includingDetached);

WEFT_IMNODES_API int32_t anodes_num_selected_nodes(void);
WEFT_IMNODES_API int32_t anodes_num_selected_links(void);
/** Writes the selected nodes' ids (or links') into `ids`, which has room for anodes_num_selected_* of them. */
WEFT_IMNODES_API void anodes_get_selected_nodes(int32_t* ids);
WEFT_IMNODES_API void anodes_get_selected_links(int32_t* ids);
WEFT_IMNODES_API void anodes_clear_node_selection(void);
WEFT_IMNODES_API void anodes_clear_link_selection(void);
WEFT_IMNODES_API void anodes_select_node(int32_t node);
WEFT_IMNODES_API void anodes_select_link(int32_t link);
WEFT_IMNODES_API bool anodes_is_node_selected(int32_t node);
WEFT_IMNODES_API bool anodes_is_link_selected(int32_t link);

#ifdef __cplusplus
}
#endif

#endif
