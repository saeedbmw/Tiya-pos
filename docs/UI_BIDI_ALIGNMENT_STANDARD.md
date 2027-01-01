# TIYA POS — Bidirectional Text and Alignment Standard

## Non-negotiable layout rule
- Keep every Window and structural layout container (Grid, DockPanel, StackPanel, WrapPanel, UniformGrid, ScrollViewer, Viewbox, TabControl and DataGrid) in LeftToRight flow unless a deliberately mirrored navigation pattern is approved as a separate design decision.
- Never set RightToLeft on a Window or a structural parent to make Persian text look correct. FlowDirection is inherited and can mirror child layout, control affordances, and ordering.
- Keep window chrome and native controls independent of text direction. The title bar, close button, window frame, and action-bar positions must not move because a Persian label is right-aligned.

## Text leaf policy
- Persian/Arabic-script labels, descriptions, names, notes, and free-text content: RightToLeft + TextAlignment.Right.
- Latin identifiers, usernames, URLs, barcodes, SKU values and technical strings: LeftToRight + TextAlignment.Left.
- Pure numeric values, amounts, dates and short numeric codes: LeftToRight; center in compact KPI/table cells or align consistently to the right in financial ledgers when column semantics require it.
- Mixed-language user input should use the text-direction and text-alignment converters at the individual TextBox/TextBlock level, not on its parent.
- Buttons keep centered content. Button groups keep their deliberate LTR placement and spacing; Persian button captions do not reverse the button order.

## Tables and forms
- DataGrid layout and column order remain LTR; each cell's text direction/alignment is selected from its value or a column-specific semantic style.
- Column headers are centered unless a specific table specification says otherwise.
- Persian field labels align right; text inputs follow the expected script. Numeric entry, barcodes and account identifiers remain LTR.
- DatePicker and its calendar affordance stay LTR so its button/icon remains in the expected position; localize the date content separately.

## Dialogs and feedback
- Dialog Window flow remains LTR. Persian message content is right-aligned; action buttons stay in their defined order and positions.
- Do not use a whole-dialog RTL setting to right-align one message.
- Custom dialog content panels remain LTR; only Persian text inputs/labels receive RTL.

## Verification checklist
- Inspect each window and popup at runtime, including title bar, close control, text inputs, tables, tabs, action buttons and message boxes.
- Check Persian, Latin, mixed-script, numeric and empty values.
- Confirm that text alignment changes do not alter panel order, tab order, button positions, column ordering or window chrome.
