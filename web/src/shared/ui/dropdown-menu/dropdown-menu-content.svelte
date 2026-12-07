<script lang="ts">
	import { cn, type WithoutChildrenOrChild } from '@/shared/lib';
	import DropdownMenuPortal from "./dropdown-menu-portal.svelte";
	import { DropdownMenu as DropdownMenuPrimitive } from "bits-ui";
	import type { ComponentProps } from "svelte";

	let {
		ref = $bindable(null),
		sideOffset = 4,
		align = "start",
		portalProps,
		class: className,
		...restProps
	}: DropdownMenuPrimitive.ContentProps & {
		portalProps?: WithoutChildrenOrChild<ComponentProps<typeof DropdownMenuPortal>>;
	} = $props();
</script>

<DropdownMenuPortal {...portalProps}>
	<DropdownMenuPrimitive.Content
		bind:ref
		data-slot="dropdown-menu-content"
		data-occludes-chat=""
		{sideOffset}
		{align}
		class={cn(
			// The floating sheet uses a solid opaque surface above Settings (`z-[350]`) without
			// opacity fade-in delay so underlying inputs or controls never bleed through on open.
			"next-shell origin-(--bits-floating-transform-origin) ring-[var(--color-field-border)] bg-[var(--menu-sheet-surface,#23262d)] text-[var(--color-text)] min-w-32 rounded-[var(--menu-sheet-radius)] p-[var(--menu-sheet-inset)] shadow-[var(--shadow-lg)] ring-1 opacity-100 data-[side=bottom]:translate-y-0 z-[350] w-(--bits-dropdown-menu-anchor-width) overflow-x-hidden overflow-y-auto outline-none data-closed:overflow-hidden",
			className
		)}
		{...restProps}
	/>
</DropdownMenuPortal>
