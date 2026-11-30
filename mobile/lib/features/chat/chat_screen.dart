import 'package:dio/dio.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:image_picker/image_picker.dart';
import 'package:material_symbols_icons/symbols.dart';

import '../../core/api/api_exception.dart';
import '../../core/api/machine_client.dart';
import '../../core/live/live_providers.dart';
import '../../core/machines/machine_store.dart';
import '../files/files_repository.dart';
import '../files/files_screen.dart';
import '../source_control/source_control_repository.dart';
import '../source_control/source_control_sheet.dart';
import '../terminal/terminal_screen.dart';
import 'chat_repository.dart';
import 'chat_widgets.dart';
import 'sessions_repository.dart';
import 'sessions_screen.dart';

/// One session's conversation on the selected machine (spec §4.1), opened from
/// the sessions list.
class ChatScreen extends ConsumerStatefulWidget {
  const ChatScreen({super.key, required this.ownedId});

  final String ownedId;

  @override
  ConsumerState<ChatScreen> createState() => _ChatScreenState();
}

class _ChatScreenState extends ConsumerState<ChatScreen> {
  final _text = TextEditingController();
  final _thread = GlobalKey<ChatThreadState>();
  var _sending = false;
  var _restoringDraft = false;

  /// Client id held across an ambiguous send failure so retrying the restored
  /// draft reuses the backend's idempotency key instead of double-submitting.
  ({
    String machineId,
    String clientId,
    String text,
    List<String> attachmentIds,
  })?
  _retrySend;

  /// Images picked for the next message, at most 8.
  final _images = <PendingImage>[];

  @override
  void initState() {
    super.initState();
    _text.addListener(_onDraftChanged);
  }

  @override
  void didUpdateWidget(covariant ChatScreen oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (oldWidget.ownedId != widget.ownedId) _retrySend = null;
  }

  void _onDraftChanged() {
    if (_restoringDraft) return;
    final retry = _retrySend;
    if (retry != null && _text.text.trim() != retry.text) {
      _retrySend = null;
    }
  }

  @override
  void dispose() {
    _text.removeListener(_onDraftChanged);
    _text.dispose();
    super.dispose();
  }

  /// The "+" sheet, then the picker. Large images are scaled down on the
  /// phone so they cost less mobile data.
  Future<void> _attach() async {
    final source = await showAttachSheet(context);
    if (source == null) return;
    final picker = ImagePicker();
    const maxEdge = 2048.0;
    final List<XFile> picked;
    try {
      picked = source == ImageSource.camera
          ? [
              ?await picker.pickImage(
                source: source,
                maxWidth: maxEdge,
                maxHeight: maxEdge,
                imageQuality: 85,
              ),
            ]
          : await picker.pickMultiImage(
              maxWidth: maxEdge,
              maxHeight: maxEdge,
              imageQuality: 85,
            );
    } on PlatformException catch (e) {
      if (mounted) {
        ScaffoldMessenger.of(context).showSnackBar(
          SnackBar(content: Text(e.message ?? "Couldn't open the picker.")),
        );
      }
      return;
    }
    if (!mounted || picked.isEmpty) return;
    setState(() {
      _retrySend = null;
      _images.addAll(
        picked.take(8 - _images.length).map((f) => PendingImage(f.path)),
      );
    });
  }

  /// Uploads each picked image not yet uploaded, showing progress on its
  /// thumbnail; false if any failed, with the error on that thumbnail.
  Future<bool> _upload(ChatNotifier chat) async {
    for (final image in _images.where((i) => i.attachmentId == null)) {
      setState(() {
        image.error = null;
        image.progress = 0;
      });
      try {
        image.attachmentId = await chat.uploadImage(
          image.path,
          onProgress: (p) {
            if (mounted) setState(() => image.progress = p);
          },
        );
      } on ApiException catch (e) {
        image.error = e.message;
      }
      if (!mounted) return false;
      setState(() => image.progress = null);
      if (image.error case final error?) {
        ScaffoldMessenger.of(
          context,
        ).showSnackBar(SnackBar(content: Text(error)));
        return false;
      }
    }
    return true;
  }

  Future<void> _send(String machineId) async {
    final text = _text.text.trim();
    if (text.isEmpty && _images.isEmpty) return;
    final chat = ref.read(chatProvider((machineId, widget.ownedId)).notifier);
    setState(() => _sending = true);
    // The text stays in the box until the images are up.
    if (!await _upload(chat)) {
      if (mounted) setState(() => _sending = false);
      return;
    }
    final images = [..._images];
    final attachmentIds = [for (final i in images) i.attachmentId!];
    final clientId = _takeOrCreateClientId(machineId, text, attachmentIds);
    // Clear first so anything typed while the send is pending is kept.
    _restoringDraft = true;
    _text.clear();
    _restoringDraft = false;
    setState(_images.clear);
    _thread.currentState?.jumpToLatest();
    setState(() => _sending = true);
    try {
      await chat.send(
        text,
        attachmentIds: attachmentIds,
        localImages: [for (final i in images) i.path],
        clientId: clientId,
      );
    } on DioException catch (e) {
      if (mounted) {
        // Give the failed message back, unless the owner has typed since.
        final textRestored = _text.text.isEmpty;
        final imagesRestored = _images.isEmpty;
        if (textRestored) {
          _restoringDraft = true;
          _text.text = text;
          _restoringDraft = false;
        }
        if (imagesRestored) _images.addAll(images);
        if (textRestored && imagesRestored && _isAmbiguousSendFailure(e)) {
          _retrySend = (
            machineId: machineId,
            clientId: clientId,
            text: text,
            attachmentIds: attachmentIds,
          );
        }
        ScaffoldMessenger.of(context).showSnackBar(
          SnackBar(content: Text(ApiException.fromDioException(e).message)),
        );
      }
    } finally {
      if (mounted) setState(() => _sending = false);
    }
  }

  String _takeOrCreateClientId(
    String machineId,
    String text,
    List<String> attachmentIds,
  ) {
    final retry = _retrySend;
    _retrySend = null;
    if (retry != null &&
        retry.machineId == machineId &&
        retry.text == text &&
        _sameIds(retry.attachmentIds, attachmentIds)) {
      return retry.clientId;
    }
    return newChatClientId();
  }

  static bool _sameIds(List<String> a, List<String> b) {
    if (a.length != b.length) return false;
    for (var i = 0; i < a.length; i++) {
      if (a[i] != b[i]) return false;
    }
    return true;
  }

  static bool _isAmbiguousSendFailure(DioException error) {
    final status = error.response?.statusCode;
    return status == null || status >= 500 || status == 408 || status == 429;
  }

  @override
  Widget build(BuildContext context) {
    final machine = ref.watch(machinesProvider).value?.selected;
    if (machine == null) return const SizedBox.shrink();
    final session = ref
        .watch(sessionsProvider(machine.id))
        .value
        ?.where((s) => s.ownedId == widget.ownedId)
        .firstOrNull;
    final chat = ref.watch(chatProvider((machine.id, widget.ownedId)));
    return Scaffold(
      appBar: AppBar(
        centerTitle: true,
        title: Column(
          children: [
            Text(
              session?.name ?? 'Chat',
              maxLines: 1,
              overflow: TextOverflow.ellipsis,
              style: Theme.of(
                context,
              ).textTheme.titleMedium?.copyWith(fontSize: 17),
            ),
            if (session != null)
              Text(
                [
                  folderName(session.project) ??
                      '${providerLabel(session.provider)} · ${session.handle}',
                  if (chat.value?.contextLeft case final left?)
                    '$left% context left',
                ].join(' · '),
                maxLines: 1,
                overflow: TextOverflow.ellipsis,
                style: Theme.of(context).textTheme.bodySmall?.copyWith(
                  fontSize: 13,
                  color: Theme.of(context).colorScheme.onSurfaceVariant,
                ),
              ),
          ],
        ),
        actions: [
          if (chat.value?.working ?? false)
            const Padding(
              padding: EdgeInsets.symmetric(horizontal: 8),
              child: RepaintBoundary(
                child: SizedBox.square(
                  dimension: 20,
                  child: CircularProgressIndicator(strokeWidth: 2),
                ),
              ),
            ),
          IconButton(
            tooltip: 'Files',
            icon: const Icon(Symbols.folder_rounded),
            onPressed: () => Navigator.of(context).push(
              MaterialPageRoute<void>(
                builder: (_) => FilesScreen(
                  files: FilesRepository(
                    ref.read(machineClientProvider(machine.id)),
                    widget.ownedId,
                  ),
                  title: folderName(session?.project) ?? session?.name,
                ),
              ),
            ),
          ),
          IconButton(
            tooltip: 'Terminal',
            icon: const Icon(Symbols.terminal_rounded),
            onPressed: () => Navigator.of(context).push(
              MaterialPageRoute<void>(
                builder: (_) => TerminalScreen(
                  ownedId: widget.ownedId,
                  title: folderName(session?.project) ?? session?.name,
                ),
              ),
            ),
          ),
          IconButton(
            tooltip: 'Source Control',
            icon: const Icon(Symbols.fork_right_rounded),
            onPressed: () => showSourceControlSheet(
              context,
              SourceControlRepository(
                ref.read(machineClientProvider(machine.id)),
                widget.ownedId,
              ),
              title: folderName(session?.project) ?? session?.name,
            ),
          ),
          IconButton(
            tooltip: 'Changes',
            icon: const Icon(Symbols.difference_rounded),
            onPressed: () => Navigator.of(context).push(
              MaterialPageRoute<void>(
                builder: (_) => ChangesScreen(
                  title: session?.name,
                  load: ref
                      .read(chatProvider((machine.id, widget.ownedId)).notifier)
                      .changes,
                ),
              ),
            ),
          ),
        ],
      ),
      body: switch (chat) {
        AsyncData(:final value) => Column(
          children: [
            Expanded(
              child: value.items.isEmpty && !value.working
                  ? const ChatNotice(
                      icon: Symbols.forum_rounded,
                      title: 'Start a conversation',
                      message:
                          'Your message goes to this session as your own turn.',
                    )
                  : ChatThread(
                      key: _thread,
                      items: value.items,
                      onOpenTools: (tools) => showToolSheet(
                        context,
                        tools,
                        ref
                            .read(
                              chatProvider((
                                machine.id,
                                widget.ownedId,
                              )).notifier,
                            )
                            .toolItem,
                      ),
                    ),
            ),
            ChatComposeBar(
              controller: _text,
              sending: _sending,
              onSend: () => _send(machine.id),
              onAttach: _attach,
              images: _images,
              onRemoveImage: (image) => setState(() {
                _images.remove(image);
                _retrySend = null;
              }),
              leading: ModelChip(session: (machine.id, widget.ownedId)),
            ),
          ],
        ),
        AsyncError(:final error) => ChatNotice(
          icon: Symbols.cloud_off_rounded,
          title: error is ApiException && error.statusCode == 404
              ? 'This session is gone'
              : "Can't reach ${machine.name}",
          message: error is ApiException
              ? error.message
              : 'Something went wrong loading the chat.',
          action: FilledButton.tonalIcon(
            onPressed: () => ref.invalidate(liveSocketProvider(machine.id)),
            icon: const Icon(Symbols.refresh_rounded),
            label: const Text('Check again'),
          ),
        ),
        _ => const Center(child: CircularProgressIndicator()),
      },
    );
  }
}
