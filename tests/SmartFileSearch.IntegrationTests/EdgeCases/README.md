# Покрытие граничных случаев из §7

| Строка §7 | Тесты | Статус |
|---|---|---|
| PDF без текстового слоя | `RunAsync_UnsupportedCorruptAndImageOnlyDocuments_ReturnsTwo`, `IndexAsync_ScannedPdf_ReturnsNoTextLayerWithoutPublishing` | added |
| Частично отсканированный PDF | `IndexAsync_PartiallyScannedPdf_PublishesAndReportsScanPages` | added |
| Пароль PDF пользователя или владельца | `IndexAsync_EncryptedPdf_UsesUserPasswordRequirement` | added |
| Повреждённый файл или неверное расширение | `IndexAsync_BadSource_ReturnsDocumentError`, `IndexAsync_NativeSignatureWithWrongExtension_UsesNativeExtractor` | covered |
| Пустой документ | `IndexAsync_EmptyDocument_ReturnsEmptyDocumentWithoutPublishing` | added |
| Файл изменён во время индексации | `BuildAsync_SourceChangesBeforePublication_PreservesOldIndexAndMarksStale`, `IndexAsync_SourceRewrittenDuringExtraction_ReportsChangedAndMarksStale`, `IndexAsync_SourceMissingOrUnreadableDuringExtraction_ReportsSourceUnavailable` | added |
| Файл перемещён или переименован | `OpenOrIndexAsync_UnchangedThenMoved_ReusesDigestAndDoesNotExtractAgain` (AC-19, NFR-4) | covered |
| Исходник удалён после индексации | `SearchAsync_DeletedSource_FindsIndexedTextAndListReportsMissingSource` | added |
| Прерывание индексации | `InitializeAsync_InterruptedBuilds_MarksFailedAndRemovesStagingIdempotently` (AC-27) | covered |
| Два экземпляра индексируют один файл | `IndexAsync_WriteLockHeldBySecondProcess_ReturnsAlreadyIndexing` | covered |
| Повреждённый индекс | `SearchAsync_CorruptedIndex_ReturnsFailureAndPersistsStale`, `SearchAsync_MissingCommitFile_ReturnsStaleOnFirstAndSubsequentCalls` | covered |
| Повреждённый app.db | `OpenAsync_CorruptedDatabase_ArchivesDatabaseAndFindsPublishedIndexByHash`, `InitializeAsync_OverwrittenDatabase_RestoresPublishedDocumentsAndSettingsWithEmptyHistory` | added |
| Некорректный словарь | `SearchAsync_InvalidDictionaryEntry_ReportsEntryAndKeepsValidRelations` | added |
| Пустой запрос или только стоп-слова | `SearchAsync_EmptyOrStopWords_ReturnsModeSpecificNoticeAndResults` | added |
| Запрос длиннее 64 понятий | `SearchAsync_MoreThan64Concepts_TruncatesAndReportsLimit` | added |
| Мало места на диске | `IndexAsync_TooLittleFreeSpace_FailsBeforeExtractionOrIndexCreation`, `IndexAsync_UnknownFreeSpace_ContinuesIndexing`, `IndexAsync_DiskFullDuringLuceneCommit_CleansStagingAndPreservesReady`, `RunAsync_DiskSpaceFailure_LocalizesRequiredMebibytes` | added |
| Документ больше 500 МиБ | `IndexAsync_SourceLargerThan500MiB_WarnsBeforeHashingOrExtraction` | added |
| Отмена поиска и debounce | `SearchAsync_CancelledCaller_ReturnsWithinHundredMillisecondsAndDoesNotQueueNewSearch` покрывает отмену в Application. Debounce 250 мс относится к UI. | T15+ |

Время `IndexedAtUtc` восстановленной записи берётся из commit индекса.
