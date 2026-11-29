<script lang="ts">
  import {
    GitContextMenu,
    type SourceControlContextMenuAction,
    type SourceControlContextMenuAnchor,
    type SourceControlContextMenuItem
  } from '@/entities/git-repository';

  interface Props {
    anchor: SourceControlContextMenuAnchor;
    items: SourceControlContextMenuItem<SourceControlContextMenuAction, string>[];
    onSelect(action: SourceControlContextMenuAction): void;
    onClose(): void;
  }

  let { anchor, items, onSelect, onClose }: Props = $props();
</script>

<GitContextMenu {anchor} {items} {onSelect} {onClose} />
