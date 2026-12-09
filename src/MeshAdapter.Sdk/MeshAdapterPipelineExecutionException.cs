using System.Text.Json.Nodes;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.ExcelImport;

namespace Meshmakers.Octo.Sdk.MeshAdapter;

internal class MeshAdapterPipelineExecutionException : PipelineExecutionException
{
    private MeshAdapterPipelineExecutionException()
    {
    }

    private MeshAdapterPipelineExecutionException(string message) : base(message)
    {
    }

    private MeshAdapterPipelineExecutionException(string message, Exception inner) : base(message, inner)
    {
    }

    /// <summary>
    /// The untruncated response body of a failed HTTP request, where the failure carries one. The
    /// message keeps only the first few hundred characters so a thrown failure stays readable; a
    /// caller that reports rather than throws restores the full text from here.
    /// </summary>
    public string? ResponseBody { get; private init; }

    /// <summary>
    /// <c>DataMapping@1</c> (AB#6589): a multi-match <c>path</c> (wildcard, recursive descent or filter) maps
    /// in place, so a <c>targetPath</c> that names somewhere else is refused instead of guessing where the N
    /// results should go.
    /// </summary>
    public static Exception DataMappingMultiMatchNeedsInPlaceTarget(INodeContext nodeContext, string path,
        string targetPath)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: DataMapping maps every element of a multi-match path (wildcard, " +
            "recursive descent or filter) in place, so targetPath must be the same as path or left out, " +
            $"but path is '{path}' and targetPath is '{targetPath}'. To write to a different location, use a " +
            "path that addresses a single value.");
    }

    /// <summary>
    /// <c>DataMapping@1</c> (AB#6589): the in-place write of a multi-match <c>path</c> does not use
    /// <c>targetValueWriteMode</c>, <c>targetValueKind</c> or <c>documentMode</c>; a value other than the
    /// default is refused rather than silently ignored.
    /// </summary>
    public static Exception DataMappingMultiMatchIgnoresWriteSetting(INodeContext nodeContext, string path,
        string setting, string value, string defaultValue)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: DataMapping maps every element of the multi-match path '{path}' in " +
            $"place, which does not use {setting}, but it is set to '{value}'. Leave {setting} at its default " +
            $"('{defaultValue}') or remove it, or use a path that addresses a single value.");
    }

    /// <summary>
    /// <c>DataMapping@1</c> (AB#6589): one element of a wildcard <c>path</c> cannot be read as the
    /// configured source value type. Names the element by its position among the matches.
    /// </summary>
    public static Exception DataMappingElementNotConvertible(INodeContext nodeContext, string path, int index,
        string sourceValueType, Exception inner)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: DataMapping: element {index} (zero based, in the order of the matches) " +
            $"of '{path}' cannot be read as {sourceValueType}: {inner.Message}", inner);
    }

    /// <summary>
    /// <c>RevealSecret@1</c> (AB#5538) could not reveal a secret. The reason names the entity, the
    /// attribute and what went wrong - never the value, which is the one thing this node must not
    /// leak through its errors.
    /// </summary>
    public static Exception RevealSecretFailed(INodeContext nodeContext, string reason, Exception? inner = null)
    {
        var message = $"[{nodeContext.NodePath}]: RevealSecret: {reason}";
        return inner == null
            ? new MeshAdapterPipelineExecutionException(message)
            : new MeshAdapterPipelineExecutionException(message, inner);
    }

    public static Exception VerifyCaptchaMisconfigured(INodeContext nodeContext, string reason)
    {
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: VerifyCaptcha: {reason}");
    }

    public static Exception PlatformOnlySecretRefused(INodeContext nodeContext, string reason)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: {reason}; its value is usable only by platform nodes and is never revealed to a pipeline.");
    }

    /// <summary><c>GetNumberRangeGapReport@1</c>: neither the number range nor a path to it is set.</summary>
    public static Exception NumberRangeNotSet(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: the number range is not set; set numberRange or numberRangePath.");
    }

    /// <summary>
    /// <c>GetNumberRangeGapReport@1</c>: the range does not exist, or the node's identity may not read it (the two
    /// are not told apart).
    /// </summary>
    public static Exception NumberRangeNotFound(INodeContext nodeContext, string numberRange)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: number range '{numberRange}' was not found or may not be read by the node's identity.");
    }

    /// <summary><c>GetNumberRangeGapReport@1</c>: the engine refused the report (fiscal year missing or not allowed).</summary>
    public static Exception NumberRangeGapReportRefused(INodeContext nodeContext, Exception inner)
    {
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: {inner.Message}", inner);
    }

    public static Exception InputValueNull(INodeContext nodeContext, string path)
    {
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: Path ${path} is null.");
    }

    /// <summary>
    /// Raised by <c>PdfOcrExtraction@1</c> when it is about to run OCR and no IronOCR licence key
    /// is configured (AB#5449). Deliberately a per-execution failure rather than a startup check:
    /// the key is needed by this one node, most adapters never run OCR, and validating it at
    /// startup would take every adapter in the estate down the day the licence expires. The
    /// message therefore has to carry the whole fix, because the operator seeing it is debugging
    /// one pipeline, not the adapter's configuration.
    /// </summary>
    public static Exception IronOcrLicenseKeyMissing(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: no IronOCR license key is configured, so this document " +
            "cannot be OCR'd. Set it via the environment variable OCTO_ADAPTER__IRONOCRLICENSEKEY " +
            "(Helm value 'secrets.ironOcrLicenseKey' on the octo-mesh-adapter chart). The adapter " +
            "starts without the key on purpose — only OCR needs it, so the failure appears here " +
            "rather than at startup. Note that a PDF carrying a usable text layer never reaches " +
            "OCR at all; this node only falls back to it for scans and image-only PDFs.");
    }

    public static Exception DelimitedValueNotScalar(INodeContext nodeContext, int recordIndex,
        int columnIndex, string valuePath)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: record {recordIndex}, column {columnIndex}: " +
            $"'{valuePath}' resolves to an object or array, which cannot be a column value.");
    }

    public static Exception DelimitedSourceNotAnArray(INodeContext nodeContext, string path)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: '{path}' must resolve to an array of records.");
    }

    public static Exception DelimitedDelimiterUnusable(INodeContext nodeContext, string? delimiter)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: delimiter '{delimiter}' must be exactly one character " +
            "and must not be a line break.");
    }

    public static Exception DelimitedReplacementUnusable(INodeContext nodeContext, string replacement)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: replacement '{replacement}' contains the delimiter or a " +
            "line break, which would only move the problem.");
    }

    public static Exception DelimitedValueBreaksStructure(INodeContext nodeContext, int recordIndex,
        int columnIndex, string value)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: record {recordIndex}, column {columnIndex}: the value " +
            $"'{Truncate(value)}' contains the delimiter or a line break and would shift every " +
            "column after it.");
    }

    public static Exception DelimitedRequiredColumnEmpty(INodeContext nodeContext, int recordIndex,
        int columnIndex)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: record {recordIndex}, column {columnIndex} is required but " +
            "rendered empty.");
    }

    public static Exception DelimitedPathNotSet(INodeContext nodeContext, string property)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: '{property}' must be a JSONPath; an empty one would " +
            "address the document root.");
    }

    public static Exception DelimitedOptionUndefined(INodeContext nodeContext, string property,
        int value)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: '{property}' has the undefined value {value}.");
    }

    public static Exception DelimitedRecordNotAnObject(INodeContext nodeContext, int recordIndex)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: record {recordIndex} is not an object, so no column value " +
            "can be read from it.");
    }

    public static Exception DelimitedSourceDisagrees(INodeContext nodeContext, string path,
        int length)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: '{path}' reports {length} record(s) but none could be " +
            "iterated; refusing to write an empty document.");
    }

    public static Exception DelimitedPathUnparsable(INodeContext nodeContext, string location,
        string path, Exception inner)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: {location}: '{path}' is not a valid JSONPath.", inner);
    }

    public static Exception DelimitedPathSelectsASet(INodeContext nodeContext, string location,
        string path)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: {location}: '{path}' selects a set of values; a column " +
            "holds exactly one, so wildcard, filter and recursive descent are not accepted.");
    }

    /// <summary>
    /// Keeps a sample of an offending value out of an unbounded message: it travels into logs and
    /// execution results, and the values this is used for are exactly the ones that can be large.
    /// </summary>
    private static string Truncate(string value)
    {
        // Escaped before it is shortened, not after: this sample is taken from values that
        // are here BECAUSE they carry a delimiter or a line break, so a raw one would split
        // the message across several lines in the log and the execution result - one failure
        // has to stay one entry, and record data must not be able to forge a second one.
        var escaped = value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);

        return escaped.Length <= 200 ? escaped : escaped[..200] + "...";
    }

    // ---- ConvertToCsv@1 ----

    public static Exception CsvConfigurationInvalid(INodeContext nodeContext, string message)
    {
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: {message}");
    }

    public static Exception CsvConfigurationInvalid(INodeContext nodeContext, string message,
        Exception inner)
    {
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: {message}", inner);
    }

    public static Exception CsvSourceNotAnArray(INodeContext nodeContext, string path)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: '{path}' must resolve to an array of records.");
    }

    public static Exception CsvRecordNotAnObject(INodeContext nodeContext, int recordIndex)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: record {recordIndex} is not an object, so no cell value " +
            "can be read from it.");
    }

    public static Exception CsvValueInvalid(INodeContext nodeContext, int recordIndex, int columnIndex,
        string message)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: record {recordIndex}, column {columnIndex}: {message}");
    }

    public static Exception DelimitedColumnsNotSet(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: columns must list at least one column.");
    }

    public static Exception DelimitedColumnNull(INodeContext nodeContext, int columnIndex)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: column {columnIndex} is null.");
    }

    public static Exception DelimitedColumnAmbiguous(INodeContext nodeContext, int columnIndex)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: column {columnIndex} sets both value and valuePath.");
    }

    public static Exception InvalidValue(object? value)
    {
        return new MeshAdapterPipelineExecutionException($"Invalid value: {value}");
    }

    public static Exception InvalidValue(INodeContext nodeContext, object? value)
    {
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: Invalid value: {value}");
    }

    public static Exception InvalidValue(INodeContext nodeContext, JsonNode? value)
    {
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: Invalid value: {value}");
    }

    public static Exception TargetCkTypeIdNotSet(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: targetCkTypeId and targetCkTypeIdPath is not set.");
    }

    public static Exception TargetCkTypeIdValueNull(INodeContext nodeContext, string? path = null)
    {
        var pathInfo = path != null ? $" at path '{path}'" : "";
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: Value of target CkTypeId is null{pathInfo}.");
    }

    public static Exception TargetRtIdNotFound(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: targetRtId and targetRtIdPath is not set.");
    }

    public static Exception TargetRtIdValueNull(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: Value of target RtId is null.");
    }

    public static Exception UpdateKindPathNotFound(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: updateKind or updateKindPath is not set.");
    }

    public static Exception AssociationRoleIdPathNotSet(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: associationRoleId or associationRoleIdPath is not set.");
    }

    public static Exception UpdateKindNull(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: Value of update kind is null.");
    }

    public static Exception AssociationRoleIdValueNull(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: Value of association role id is null.");
    }

    public static Exception GraphDirectionNotSet(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: Graph direction is not set. Please set graphDirection or graphDirectionPath.");
    }

    public static Exception OriginCkTypeIdNotSet(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: Origin CkTypeId is not set. Please set originCkTypeId or originCkTypeIdPath.");
    }

    public static Exception OriginCkTypeIdValueNull(INodeContext nodeContext, string? path = null)
    {
        var pathInfo = path != null ? $" at path '{path}'" : "";
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: Value of origin CkTypeId is null{pathInfo}.");
    }

    public static Exception OriginRtIdsNotSet(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: Origin RtIds are not set. Please set originRtId or originRtIdPath.");
    }

    public static Exception OriginRtIdNotFound(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: originRtId and originRtIdPath is not set.");
    }

    public static Exception OriginRtIdValueNull(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: Value of origin RtId is null.");
    }

    public static Exception CkTypeIdNotSet(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: CkTypeId is not set. Please set ckTypeId or ckTypeIdPath.");
    }

    public static Exception CkTypeIdValueNull(INodeContext nodeContext, string path)
    {
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: No CkTypeId found at path '{path}'.");
    }

    public static Exception GlobalConfigurationParameterNotFound(INodeContext nodeContext, string configurationName, string configurationValue)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Global configuration parameter '{configurationName}' with value '{configurationValue}' not found.");
    }

    public static Exception WellKnownNameNotSet(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: WellKnownName is not set. Please set wellKnownName or wellKnownNamePath.");
    }

    public static Exception WellKnownNameValueNull(INodeContext nodeContext, string path)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: No WellKnownName found at path '{path}'. Please ensure the value is set at the specified path.");
    }

    public static Exception NoRecipientsFound(INodeContext nodeContext, string toPathName, string toPathValue)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: No recipients found for path '{toPathName}' with value '{toPathValue}'. Please check the configuration.");
    }

    public static Exception CannotSendMail(INodeContext nodeContext, Exception exception)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Cannot send e-mail: {exception.Message}", exception);
    }

    public static Exception CannotUploadViaSftp(INodeContext nodeContext, Exception exception)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Cannot upload file via SFTP: {exception.Message}", exception);
    }

    public static Exception UnencodableContent(INodeContext nodeContext, string encodingName, string countText,
        string codePoints)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: {countText} character(s) of the string content are not representable in encoding '{encodingName}' and onEncodingError is 'Fail'. Offending code points: {codePoints}. The upload was aborted; no file was written to the target.");
    }

    public static Exception NoFileSourceSpecified(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: No file source specified. Set either Path for string content or FileRtId/FileRtIdPath for binary files.");
    }

    public static Exception AmbiguousFileSource(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Multiple file sources specified. Set either Path for string content or FileRtId/FileRtIdPath for binary files, not both.");
    }

    public static Exception FileNameNotConfigured(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: File name is not configured. Set either FileName or FileNamePath.");
    }

    public static Exception InvalidFileName(INodeContext nodeContext, string fileName)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Invalid file name '{fileName}'. Path components are stripped to the final segment; traversal segments such as '..' are not allowed.");
    }

    public static Exception SftpAuthNotConfigured(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: No SFTP authentication configured. Set either Password or PrivateKey in the server configuration.");
    }

    public static Exception InvalidMaxConcurrentConnections(INodeContext nodeContext, string serverConfigurationName,
        int value)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: SFTP server configuration '{serverConfigurationName}': MaxConcurrentConnections must be greater than zero, but was {value}.");
    }

    public static Exception CannotDecodeContent(INodeContext nodeContext, string encodingName)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Downloaded content is not valid '{encodingName}'. Set the correct encoding, or switch OnEncodingError to Replace to accept a lossy read.");
    }

    public static Exception NoRemotePathSpecified(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: No remote path specified. Set either 'remotePath' or 'remotePathPath'.");
    }

    public static Exception FilePatternNotConfigured(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: File pattern is not configured. Set 'filePattern', for example \"AR*TXT\".");
    }

    public static Exception RemoteDirectoryNotConfigured(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Remote directory is not configured. Set 'remoteDirectory', for example \"/out\".");
    }

    public static Exception SftpSlotWaitTimedOut(INodeContext nodeContext, string serverConfigurationName,
        int waitSeconds)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: SFTP server configuration '{serverConfigurationName}': no free connection slot after {waitSeconds}s. Either transfers are stalling or MaxConcurrentConnections is too low for the pipeline.");
    }

    public static Exception NegativeSftpTimeout(INodeContext nodeContext, string serverConfigurationName,
        string propertyName, int value)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: SFTP server configuration '{serverConfigurationName}' has {propertyName} = {value}. Use zero to keep the default or a positive number of seconds.");
    }

    public static Exception SftpTimeoutTooLarge(INodeContext nodeContext, string serverConfigurationName,
        string propertyName, int value, int maximumSeconds)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: SFTP server configuration '{serverConfigurationName}' has {propertyName} = {value}, which is beyond the {maximumSeconds}s the underlying timers accept. Use zero to keep the default or a smaller number of seconds.");
    }

    public static Exception InvalidSftpServerConfiguration(INodeContext nodeContext, string serverConfigurationName,
        Exception exception)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: SFTP server configuration '{serverConfigurationName}' cannot be read: {exception.Message}", exception);
    }

    public static Exception SftpFileTooLarge(INodeContext nodeContext, string remotePath, long? size, long maxBytes)
    {
        var reported = size is null
            ? "outgrew that while it was being read"
            : $"is {size} byte(s)";

        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Remote file '{remotePath}' {reported}, and MaxFileSizeBytes allows {maxBytes}. The whole file is held in memory and decoded to a string, so raise MaxFileSizeBytes only as far as this adapter can afford.");
    }

    public static Exception InvalidMaxFileSizeBytes(INodeContext nodeContext, long value)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: MaxFileSizeBytes must be greater than zero, but was {value}. There is no unlimited setting: the content is read into memory and decoded to a string, so an unbounded read would decide this adapter's memory from the remote side.");
    }

    public static Exception CannotListViaSftp(INodeContext nodeContext, Exception exception)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Cannot list directory via SFTP: {exception.Message}", exception);
    }

    public static Exception CannotDownloadViaSftp(INodeContext nodeContext, Exception exception)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Cannot download file via SFTP: {exception.Message}", exception);
    }

    public static Exception CannotDeleteViaSftp(INodeContext nodeContext, string remotePath, Exception exception)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Cannot delete file '{remotePath}' via SFTP: {exception.Message}", exception);
    }

    public static Exception SftpFileNotFound(INodeContext nodeContext, string remotePath)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Remote file '{remotePath}' does not exist and OnMissingFile is 'Fail'. Use 'Ignore' where a file someone else already removed is an acceptable outcome, for example when a run is repeated after a partial pass.");
    }

    public static Exception RemotePathIsDirectory(INodeContext nodeContext, string remotePath)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Remote path '{remotePath}' ends with '/', which names a directory. This node deletes exactly one file.");
    }

    /// <summary>
    /// <c>SftpDelete@1</c> (AB#8284): one half of the expected identity is configured and the other
    /// is not. Deleting with half a check would look checked and is not.
    /// </summary>
    public static Exception SftpDeleteIdentityIncomplete(INodeContext nodeContext, string missingProperty)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: The expected identity of the file is its length and its last write time together, and {missingProperty} or {missingProperty}Path is not set. Set both, statically or from the data context, or neither to delete without a check.");
    }

    /// <summary>
    /// <c>SftpDelete@1</c> (AB#8284): <c>OnIdentityMismatch</c> is <c>Warn</c> and no expected identity
    /// is configured, so nothing would be compared. Ignored, the setting would delete the file
    /// unchecked; <c>Fail</c> cannot be told from the default, so only <c>Warn</c> can be refused.
    /// </summary>
    public static Exception SftpDeleteWarnWithoutIdentity(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: OnIdentityMismatch is 'Warn', but no expected identity is configured, so the file would be deleted without a check. Set ExpectedLength or ExpectedLengthPath and ExpectedLastWriteTimeUtc or ExpectedLastWriteTimeUtcPath - a key written without a value counts as not set - or remove 'Warn'. Nothing was deleted.");
    }

    /// <summary>
    /// <c>SftpDelete@1</c> (AB#8284): an identity path is present but blank. Read as "not set" it
    /// would turn the check off without a word.
    /// </summary>
    public static Exception SftpDeleteIdentityPathBlank(INodeContext nodeContext, string property)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: {property} is set but blank. Name the path of the value in the data context; a blank path is not read as \"no check\". Nothing was deleted.");
    }

    /// <summary>
    /// <c>SftpDelete@1</c> (AB#8284): a configured part of the expected identity resolved to a value
    /// that cannot be compared, so nothing is deleted. A text longer than any valid value (the
    /// longest, a time with seven fractional digits, has 28 characters) is not shown, only its
    /// length: a path that points at the wrong node can hand over a whole file content.
    /// </summary>
    public static Exception SftpDeleteIdentityValueInvalid(INodeContext nodeContext, string source, object? value,
        string expectation)
    {
        const int shownCharacters = 32;
        var shown = value switch
        {
            null => "no value",
            string { Length: > shownCharacters } text => $"a text of {text.Length} characters",
            string text => $"'{text}'",
            _ => $"{Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)} ({value.GetType().Name})"
        };
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: {source} resolved to {shown}, but the expected identity needs {expectation}. Nothing was deleted, because the file cannot be checked.");
    }

    /// <summary>
    /// <c>SftpDelete@1</c> (AB#8284): the expected last write time is the one <c>SftpList@1</c> writes
    /// for a server that reported none. Accepted, it would leave the length as the only check.
    /// </summary>
    public static Exception SftpDeleteIdentityTimeNotReported(INodeContext nodeContext, string source, string value)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: {source} resolved to '{value}': 0001-01-01T00:00:00Z means the server reported no last write time, and the check needs one. Nothing was deleted, because the file cannot be checked.");
    }

    /// <summary>
    /// <c>SftpDelete@1</c> (AB#8284) with <c>OnIdentityMismatch: Fail</c>: the file under the listed
    /// name is not the one that was listed. Nothing was moved.
    /// </summary>
    public static Exception SftpFileIdentityChanged(INodeContext nodeContext, string remotePath, string expected,
        string found)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Remote file '{remotePath}' is not the file that was listed: expected {expected}, found {found}. It was not touched and stays under its name. OnIdentityMismatch is 'Fail'; use 'Warn' where a file delivered again under the same name is an expected event.");
    }

    /// <summary>
    /// <c>SftpDelete@1</c> (AB#8284): moving the matching file aside failed, so nothing was deleted.
    /// The node cannot tell why, so the text names the likely causes, and it names the temporary
    /// path and the listed identity for a connection that broke after the server carried out the
    /// move.
    /// </summary>
    public static Exception CannotMoveAsideViaSftp(INodeContext nodeContext, string remotePath, string parkedPath,
        string expected, Exception exception)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Cannot move file '{remotePath}' aside to '{parkedPath}' via SFTP before deleting it: {WithoutFinalStop(exception.Message)}. Nothing was deleted. Possible causes include a missing right to rename in the file's directory and a file name the server cannot hold with the 45 characters the temporary name adds. If the connection broke after the server carried out the move, the file is under '{parkedPath}': compare it with the listing (expected {expected}) before deleting it, and to have it processed give it a free name - '{remotePath}' only while '{remotePath}' is free.",
            exception);
    }

    /// <summary>
    /// <c>SftpDelete@1</c> (AB#8284): the file under the temporary name was checked and is the one
    /// that was listed, but deleting it failed - possibly after the server carried it out. Deleting
    /// it there is safe; renaming it back would offer it for processing again.
    /// </summary>
    public static Exception CannotDeleteMovedAsideViaSftp(INodeContext nodeContext, string remotePath,
        string parkedPath, Exception exception)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Cannot delete file '{remotePath}' via SFTP: it was moved aside to '{parkedPath}' and checked there - it is the file that was listed - but deleting it failed, and if only the answer was lost it is gone already: {WithoutFinalStop(exception.Message)}. SftpList@1 lists it there only for a pattern that contains '.sftpdelete-'; deleting it there finishes what this node started. Rename it back only if it is to be processed again, and to '{remotePath}' only while '{remotePath}' is free.",
            exception);
    }

    /// <summary>
    /// <c>SftpDelete@1</c> (AB#8284): the file under the temporary name does not have the identity
    /// that was listed. The node cannot tell why: it was replaced between the check under the listed
    /// name and the move (then nobody has read it), or the server's rename changed its length or
    /// last write time (then it is the listed file). Fails whatever <c>OnIdentityMismatch</c> says,
    /// because the file needs a person.
    /// </summary>
    public static Exception SftpReplacedFileLeftAside(INodeContext nodeContext, string remotePath,
        string parkedPath, string expected, string found)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Remote file '{remotePath}' was moved aside to '{parkedPath}', and the file there does not have the identity that was listed (expected {expected}, found {found}). Either it was replaced between the check and the move - then it has not been read - or this server changes the length or the last write time of a file it renames - then it is the file that was listed. It stays under '{parkedPath}', where SftpList@1 lists it only for a pattern that contains '.sftpdelete-', and nothing was deleted. Compare it with what this run processed before you delete it; to have it processed, give it a free name - '{remotePath}' only while '{remotePath}' is free.");
    }

    /// <summary>
    /// <c>SftpDelete@1</c> (AB#8284): reading the file under the temporary name failed, so whether it
    /// is the one that was listed is unknown. Nothing was deleted. Names the listed identity to
    /// compare it with.
    /// </summary>
    public static Exception SftpMovedAsideFileUnchecked(INodeContext nodeContext, string remotePath,
        string parkedPath, string expected, Exception exception)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Cannot delete file '{remotePath}' via SFTP: it was moved aside to '{parkedPath}', and reading it there failed: {WithoutFinalStop(exception.Message)}. Whether '{parkedPath}' holds the file that was listed is unknown, and nothing was deleted. Compare it with the listing (expected {expected}) before deleting it; to have it processed, give it a free name - '{remotePath}' only while '{remotePath}' is free.",
            exception);
    }

    /// <summary>
    /// A server or library message ends with its own full stop more often than not; embedded in
    /// a sentence that continues, it would read as two.
    /// </summary>
    private static string WithoutFinalStop(string message)
    {
        return message.TrimEnd().TrimEnd('.');
    }

    public static Exception BlankHostKeyFingerprint(INodeContext nodeContext, string serverConfigurationName)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: SFTP server configuration '{serverConfigurationName}' has a blank HostKeyFingerprint. Remove the property to connect without host key verification, or set the SHA-256 fingerprint of the expected key.");
    }

    public static Exception SftpHostKeyMismatch(INodeContext nodeContext, string host, string expectedFingerprint,
        string presentedFingerprint)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Host key of '{host}' does not match the configured fingerprint. Expected '{expectedFingerprint}', server presented '{presentedFingerprint}'. Update HostKeyFingerprint in the server configuration if the key was rotated deliberately.");
    }

    public static Exception BinaryNotFound(INodeContext nodeContext, string rtId)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Binary file with RtId '{rtId}' not found in storage.");
    }

    public static Exception FileSystemItemNotFound(INodeContext nodeContext, string rtId)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: FileSystemItem with RtId '{rtId}' not found. " +
            "Ensure the RtId points to a System.Files/FileSystemItem (or, before the migration, System.Reporting/FileSystemItem) entity on this tenant.");
    }

    public static Exception FileSystemItemMissingBinary(INodeContext nodeContext, string rtId)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: FileSystemItem '{rtId}' has no Content.BinaryId set. " +
            "The entity exists but is not bound to a binary payload.");
    }

    public static Exception PathParameterNameMissing(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: Path parameter name is missing. Please set the Name property.");
    }

    public static Exception PathParameterValueMissing(INodeContext nodeContext, string pathParamName)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Path parameter value is missing for parameter '{pathParamName}'. Please set the Value or ValuePath property.");
    }

    public static Exception FileSystemFolderUriMissing(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: FileSystemFolderUri is missing. Please set the FileSystemFolderUri property.");
    }

    public static Exception ReportDefinitionUriMissing(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: ReportDefinitionUri is missing. Please set the ReportDefinitionUri property.");
    }

    public static Exception ReportParameterNameReserved(INodeContext nodeContext, string name)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: The report parameter name '{name}' is reserved for the report output format. " +
            "Set the OutputFormat property of the node instead, or rename the report parameter.");
    }

    public static Exception ReportRequestFailed(INodeContext nodeContext, string requested, string failure,
        string? serviceMessage, string? hint = null)
    {
        // The service answers {"errorMessage": ...}; any other body is quoted as it is, shortened.
        // Redacted before it is parsed and cut: a cut could split a registered value so that it is no longer masked.
        var detail = nodeContext.SecretRegistry?.Redact(serviceMessage) ?? serviceMessage;
        try
        {
            if (JsonNode.Parse(detail ?? string.Empty) is JsonObject json &&
                json["errorMessage"]?.GetValue<string>() is { } errorMessage)
            {
                detail = errorMessage;
            }
        }
        catch (Exception)
        {
            // not JSON: the raw text is the message
        }

        // Again after the parse: unescaping the JSON string can turn text into a registered value that was not
        // visible in the raw body (and the cut below must see the masked text).
        detail = nodeContext.SecretRegistry?.Redact(detail) ?? detail;

        if (detail is { Length: > 500 })
        {
            detail = detail[..500] + "...";
        }

        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: The report request for output format '{requested}' failed ({failure}): " +
            $"{(string.IsNullOrWhiteSpace(detail) ? "no message from the report service" : detail)}" +
            (hint == null ? string.Empty : $". {hint}"));
    }

    public static Exception ReportNotPrepared(INodeContext nodeContext, string requested, string failure,
        string message)
    {
        var detail = nodeContext.SecretRegistry?.Redact(message) ?? message;
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: The report for output format '{requested}' could not be prepared, nothing was " +
            $"sent to the report service ({failure}): {detail}");
    }

    public static Exception ReportAnsweredButNodeFailed(INodeContext nodeContext, string requested, string failure,
        string message)
    {
        var detail = nodeContext.SecretRegistry?.Redact(message) ?? message;
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: The report service answered the request for output format '{requested}', but " +
            $"the node failed while processing the answer ({failure}): {detail}. The report may already be stored; " +
            "check the target folder before running the pipeline again.");
    }

    public static Exception ReportOutputFormatNotConfirmed(INodeContext nodeContext, string requested,
        string? confirmed)
    {
        // Only a known format name is quoted: the value comes from the service answer and is otherwise unchecked.
        ReportOutputFormatDto? known = confirmed != null && !int.TryParse(confirmed, out _) &&
                                       Enum.TryParse<ReportOutputFormatDto>(confirmed, true, out var parsed) &&
                                       Enum.IsDefined(parsed)
            ? parsed
            : null;
        var confirmation = confirmed == null
            ? "no output format"
            : known != null
                ? $"output format '{known}'"
                : "an output format value that is no known format name";
        // Only a missing or a Pdf confirmation points to a service that does not know the parameter.
        var hint = confirmed == null || known == ReportOutputFormatDto.Pdf
            ? "The report service is most likely too old to render this format and stored a PDF instead; update " +
              "the report service or set OutputFormat to Pdf."
            : "The stored file is not in the requested format; check the report service before running the " +
              "pipeline again.";
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: The report was requested in output format '{requested}', but the report " +
            $"service confirmed {confirmation}. {hint}");
    }

    public static Exception ReportFileNamePrefixMissing(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: ReportFileNamePrefix is missing. Please set the ReportFileNamePrefix property.");
    }

    public static Exception RtIdNotSet(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: RtId is not set. Please set rtId or rtIdPath.");
    }

    public static Exception DataContextIsNull(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: Data context is null. Please ensure the data context is set before execution.");
    }

    public static Exception RtIdValueNull(INodeContext nodeContext, string? rtIdPath)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Value of RtId is null. Please ensure the value is set at path '{rtIdPath}'.");
    }


    public static Exception NoWellKnownNameValue(int layer, int lineNumber)
    {
        return new MeshAdapterPipelineExecutionException(
            $"No well-known name value found for layer {layer} at line {lineNumber}. Please ensure the well-known name is set correctly.");
    }

    public static Exception NoWellKnownNamesFound(int iLayer)
    {
        return new MeshAdapterPipelineExecutionException(
            $"No well-known names found for layer {iLayer}. Please ensure the well-known names are set correctly.");
    }

    public static Exception UnknownActionType(ColumnContext.ActionType actionType)
    {
        return new MeshAdapterPipelineExecutionException(
            $"Unknown action type: {actionType}. Please ensure the action type is valid and supported.");
    }

    public static Exception NoWellKnownNamesFoundForLayer(int iLayer)
    {
        return new MeshAdapterPipelineExecutionException(
            $"No well-known names found for layer {iLayer}. Please ensure the well-known configuration are set correctly.");
    }

    public static Exception NoEntityFound(int iLayer, string name)
    {
        return new MeshAdapterPipelineExecutionException(
            $"No entity found for layer {iLayer} with name '{name}'. Please ensure the entity exists and is correctly configured.");
    }

    public static Exception ParentNotFound(int iLayer)
    {
        return new MeshAdapterPipelineExecutionException(
            $"Parent not found for layer {iLayer}. Please ensure the parent entity is correctly configured and exists.");
    }

    public static Exception UnknownImportType(string importType)
    {
        return new MeshAdapterPipelineExecutionException(
            $"Unknown import type: {importType}. Please ensure the import type is valid and supported.");
    }

    public static Exception NotificationTemplateNotFound(INodeContext nodeContext, string templateName)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Notification template '{templateName}' not found. Please ensure the template exists and is correctly configured.");
    }

    public static Exception NotificationTemplateNameNotSet(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Notification template name is not set. Please set NotificationTemplateName or NotificationTemplateNamePath.");
    }

    public static Exception NotificationTemplateNameValueNull(INodeContext nodeContext, string path)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: No notification template name found at path '{path}'. Please ensure the value is set at the specified path.");
    }

    public static Exception NotificationPreferenceRtIdInvalid(INodeContext nodeContext, string path, string? value)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: '{value}' at path '{path}' is not a notification preference rtId.");
    }

    public static Exception NotificationSubscriptionIncomplete(INodeContext nodeContext, string subscriptionName,
        string missing)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Subscription '{subscriptionName}' has no {missing}. Open the subscription and pick one.");
    }

    /// <summary>
    /// The user of a notification recipient no longer exists. The message names the recipient by its
    /// notification preference rtId, never by the user's subject id: the message reaches logs and events.
    /// </summary>
    public static Exception NotificationRecipientMissing(INodeContext nodeContext, string subscriptionName,
        string preferenceRtId)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: The user of recipient '{preferenceRtId}' of subscription '{subscriptionName}' no longer exists. Delete the recipient.");
    }

    public static Exception NotificationRecipientDuplicate(INodeContext nodeContext, string subscriptionName,
        string recipient)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: {recipient} already gets subscription '{subscriptionName}' as an older recipient, so this one sends nothing. Delete it.");
    }

    public static Exception NotificationQueryNotSupported(INodeContext nodeContext, string subscriptionName,
        string queryType)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Subscription '{subscriptionName}' uses a {queryType}; notifications support simple runtime queries only.");
    }

    public static Exception NotificationRenderFailed(INodeContext nodeContext, string subscriptionName,
        Exception inner)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Subscription '{subscriptionName}': {inner.Message}", inner);
    }

    public static Exception NotificationStateMissing(INodeContext nodeContext, string path)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: No prepared notification found at path '{path}'. Place PrepareNotification@1 before this node.");
    }

    public static Exception NotificationQueryFiltersThroughAssociations(INodeContext nodeContext,
        string subscriptionName)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Subscription '{subscriptionName}': the query filters on an associated entity. A notification sees a row as new when the row itself changes, so a change of the associated entity would never be noticed. Filter on attributes of the queried type only; columns may still show associated values.");
    }


    public static Exception NotificationQueryNavigatesInFilterMode(INodeContext nodeContext,
        string subscriptionName)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Subscription '{subscriptionName}': the query's columns read associated entities in Filter mode, so a row would appear in or vanish from the result when an associated entity changes, which a notification cannot notice. Set the query's navigation mode to Include; rows without the association are then mailed with empty cells.");
    }

    public static Exception FileNameNull(INodeContext nodeContext, string? fileNamePath)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: File name is null. Please ensure the file name is set at path '{fileNamePath}'.");
    }

    public static Exception ContentTypeNull(INodeContext nodeContext, string? cContentTypePath)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Content type is null. Please ensure the content type is set at path '{cContentTypePath}'.");
    }

    public static Exception ContentLengthNull(INodeContext nodeContext, string? contentLengthPath)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Content length is null. Please ensure the content length is set at path '{contentLengthPath}'.");
    }

    public static Exception RepositoryOperationFailed(Exception exception)
    {
        return new MeshAdapterPipelineExecutionException(
            $"Repository operation failed: {exception.Message}", exception);
    }

    public static Exception RootFolderNotFound(string rootFolderWellKnownName)
    {
        return new MeshAdapterPipelineExecutionException(
            $"Root folder with well-known name '{rootFolderWellKnownName}' not found. Please ensure the root folder exists and is correctly configured.");
    }

    public static Exception RepositoryUpdateOperationFailed(OperationResult operationResult)
    {
        return new MeshAdapterPipelineExecutionException(
            $"Repository update operation failed: {operationResult}");
    }

    public static Exception RootFolderWellKnownNameNotSet(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Root folder well-known name is not set. Please ensure the RootFolderWellKnownName property is set.");
    }

    public static Exception ProcessingError(INodeContext nodeContext, Exception exception)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Processing error: {exception.Message}", exception);
    }

    public static Exception ContextTooLarge(INodeContext nodeContext, int fullContextLength, int i)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Context too large: {fullContextLength} tokens (max {i}). Please reduce the context size.");
    }

    public static Exception FileTooLarge(INodeContext nodeContext, int pdfDataLength, int maxLength)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: File too large: {pdfDataLength} bytes (max {maxLength}). Please reduce the file size.");
    }

    public static Exception QueryNotFound(INodeContext nodeContext, OctoObjectId queryRtId)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Query with RtId '{queryRtId}' not found.");
    }

    public static Exception EntityNotFound(INodeContext nodeContext, OctoObjectId rtId)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Entity with RtId '{rtId}' not found.");
    }

    public static Exception FileContentNotFound(INodeContext nodeContext, OctoObjectId rtId)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: File system item '{rtId}' has no binary content.");
    }

    public static Exception UnsupportedQueryType(INodeContext nodeContext, string queryTypeName)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Unsupported query type '{queryTypeName}'.");
    }

    public static Exception StreamDataNotEnabled(INodeContext nodeContext, string tenantId)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Stream data repository is not available for tenant '{tenantId}'. " +
            "Ensure stream data is enabled for the tenant (AddCrateDbStreamDataRepository() during startup).");
    }

    public static Exception ArchiveRtIdMissing(INodeContext nodeContext, OctoObjectId queryRtId)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Stream-data query '{queryRtId}' has no ArchiveRtId set. " +
            "The query must reference the CkArchive it reads from.");
    }

    public static Exception ArchiveNotFound(INodeContext nodeContext, OctoObjectId archiveRtId)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Archive '{archiveRtId}' was not found in the runtime model. " +
            "Check the configured ArchiveRtId; a soft-deleted archive is not readable either.");
    }

    public static Exception StreamDataArchiveQueryFailed(INodeContext nodeContext,
        OctoObjectId archiveRtId, Exception inner)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Reading archive '{archiveRtId}' failed: {inner.Message}",
            inner);
    }

    public static Exception StreamDataTimeRangeInvalid(INodeContext nodeContext, DateTime? from,
        DateTime? to)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: The time range From '{from:O}' / To '{to:O}' is empty. " +
            "From must be earlier than To.");
    }

    public static Exception StreamDataLimitInvalid(INodeContext nodeContext, int? limit)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Limit '{limit}' is not a valid row cap. " +
            "Provide a value greater than zero, or leave it unset to read every matching row.");
    }

    public static Exception UnknownStreamDataColumn(INodeContext nodeContext, string column,
        string usage, string knownColumns)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: '{column}' is not a column of this archive and cannot be " +
            $"used for {usage}. The storage layer would ignore it without an error, so the query is " +
            $"refused instead. Available: {knownColumns}.");
    }

    public static Exception GapDetectionRequiresWindowedArchive(INodeContext nodeContext,
        OctoObjectId archiveRtId)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Gap detection needs an archive that stores a row window, " +
            $"but '{archiveRtId}' is a raw archive holding single timestamps. There is no interval " +
            "coverage to check — remove GapsTargetPath, or point the node at a time-range or " +
            "rollup archive.");
    }

    public static Exception GapDetectionTimeRangeRequired(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Gap detection needs both From and To — coverage can only be " +
            "judged against a closed time range. Set them literally or via FromPath / ToPath.");
    }

    public static Exception GapsOnlyWithoutTarget(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: GapsOnly skips the data query, so GapsTargetPath must be set " +
            "— otherwise the node would produce no output at all.");
    }

    public static Exception AggregationColumnsMissing(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: No aggregations configured. Provide at least one entry with " +
            "an attribute path and a function (Count, Minimum, Maximum, Average, Sum or Integral).");
    }

    public static Exception IntegralTimeRangeRequired(INodeContext nodeContext, string column)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Integral on '{column}' needs both ends of the time range: set From/To " +
            "(or FromPath/ToPath). The integral is taken over [From, To) in value unit x hours.");
    }

    public static Exception UnsupportedAggregationFunction(INodeContext nodeContext, string function,
        string attributePath)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Aggregation '{function}' on '{attributePath}' is not " +
            "supported here. Available: Count, Minimum, Maximum, Average, Sum, Integral. A time-weighted " +
            "average and a state duration need per-column metadata this node cannot carry — use " +
            "GetQueryById@1 with a persisted query that defines the aggregation per column.");
    }

    public static Exception AggregationGapGuardFailed(INodeContext nodeContext,
        OctoObjectId archiveRtId, string incompleteSeries)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: RequireGapFree is set, but archive '{archiveRtId}' does not " +
            $"cover the requested range for every entity — {incompleteSeries}. Aggregating anyway " +
            "would return a figure that looks valid but is too low, so the node stops instead.");
    }

    public static Exception GapScanRowLimitInvalid(INodeContext nodeContext, int? maxRows)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: MaxGapScanRows '{maxRows}' is not a usable cap. Provide a " +
            "value greater than zero, or leave it unset for the default. To scan without a practical " +
            "cap, set it to the largest possible integer rather than zero.");
    }

    public static Exception ExpectedIntervalInvalid(INodeContext nodeContext, TimeSpan interval)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: ExpectedInterval '{interval}' must be greater than zero — " +
            "the gap counts divide by it. Leave it unset to use the period declared on the archive.");
    }

    public static Exception GapScanRowLimitExceeded(INodeContext nodeContext, int maxRows)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: The gap scan hit its row cap of {maxRows}. A report built " +
            "from a truncated scan would invent gaps, so the node fails instead. Narrow the time " +
            "range or the set of entities, or raise MaxGapScanRows.");
    }

    public static Exception DetectGapsRequiresWindowedArchive(INodeContext nodeContext,
        OctoObjectId archiveRtId)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: ArchiveRtId '{archiveRtId}' is a raw archive holding single " +
            "timestamps. DetectStreamDataGaps checks archives that store a row window per value — " +
            "point ArchiveRtId at a time-range or rollup archive.");
    }

    public static Exception DetectGapsBoundaryRequired(INodeContext nodeContext, string property,
        string pathProperty)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: {property} is required — gaps can only be judged against a " +
            $"closed period. Set {property} (a timestamp with UTC offset) or {pathProperty}.");
    }

    public static Exception DetectGapsSeriesRequired(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: No series configured. Set RtIds or RtIdsPath to the runtime " +
            "ids of the series to check — a series without any data can only be reported when it is " +
            "named.");
    }

    public static Exception DetectGapsIntervalUnknown(INodeContext nodeContext, OctoObjectId archiveRtId)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: ExpectedInterval is not set and archive '{archiveRtId}' " +
            "declares no period. Set ExpectedInterval to the length of one value slot, e.g. " +
            "'00:15:00'.");
    }

    public static Exception DetectGapsTooManySlots(INodeContext nodeContext, TimeSpan interval, long maxSlots)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: ExpectedInterval '{interval}' divides the period into {maxSlots} slots " +
            "or more, more than the slot counts can hold. Use a longer ExpectedInterval or a shorter period.");
    }

    public static Exception DetectGapsValidityPeriodInvalid(INodeContext nodeContext, string entry,
        DateTime from, DateTime to)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: {entry}: from '{from:O}' is not before to '{to:O}'. A validity " +
            "period is the half-open range [from, to); leave 'to' unset for an open end.");
    }

    public static Exception DetectGapsValidityEntryInvalid(INodeContext nodeContext, string entry,
        string reason)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: {entry}: {reason} A validity period needs 'rtId' (a runtime id), " +
            "'from' and optionally 'to' (ISO-8601 timestamps with UTC offset).");
    }

    public static Exception DetectGapsMissingCountTooLarge(INodeContext nodeContext, string rtId)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: The missing slots of series '{rtId}' exceed what a count can hold. " +
            "Use a longer ExpectedInterval or a shorter period.");
    }

    public static Exception InvalidRtId(INodeContext nodeContext, string value)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: The value '{value}' is not a valid runtime id.");
    }

    public static Exception InvalidDateTimeAtPath(INodeContext nodeContext, string path, object? value)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: The value '{value}' at path '{path}' cannot be read as a date/time. " +
            "Provide an ISO-8601 timestamp; values without a time-zone offset are interpreted as UTC.");
    }

    public static Exception InvalidIntegerAtPath(INodeContext nodeContext, string path, object? value)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: The value '{value}' at path '{path}' cannot be read as a 32-bit integer.");
    }

    public static Exception StreamDataQueryFailed(INodeContext nodeContext, OctoObjectId queryRtId,
        Exception inner)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Execution of stream-data query '{queryRtId}' failed: {inner.Message}",
            inner);
    }

    public static Exception DownsamplingColumnsMissing(INodeContext nodeContext, OctoObjectId queryRtId)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Downsampling query '{queryRtId}' has no aggregation columns. " +
            "A downsampling query must define at least one column (attribute path + aggregation type).");
    }

    public static Exception DownsamplingTimeRangeInvalid(INodeContext nodeContext, OctoObjectId queryRtId,
        DateTime? from, DateTime? to)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Downsampling query '{queryRtId}' needs a time range with From < To " +
            $"(effective From='{from?.ToString("O") ?? "<null>"}', To='{to?.ToString("O") ?? "<null>"}'). " +
            "Set it on the query entity or override it with From/To (or FromPath/ToPath) on the node.");
    }

    public static Exception DownsamplingLimitInvalid(INodeContext nodeContext, OctoObjectId queryRtId, int? limit)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Downsampling query '{queryRtId}' needs a positive bucket count " +
            $"(effective Limit='{limit?.ToString() ?? "<null>"}'). Set Limit on the query entity or override it " +
            "with Limit (or LimitPath) on the node.");
    }

    public static Exception UnsupportedAggregationType(INodeContext nodeContext, string aggregationType)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Aggregation '{aggregationType}' cannot be executed as a downsampling " +
            "aggregation. Supported: Count, Minimum, Maximum, Average, Sum.");
    }

    public static Exception SeriesResolutionFailed(INodeContext nodeContext, OctoObjectId queryRtId,
        Exception inner)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Resolution-aware archive selection for query '{queryRtId}' failed: " +
            $"{inner.Message}", inner);
    }

    public static Exception AggregationResultNull(INodeContext nodeContext, OctoObjectId queryRtId)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Aggregation result is null for query '{queryRtId}'.");
    }

    public static Exception FieldAggregationResultNull(INodeContext nodeContext, OctoObjectId queryRtId)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Field aggregation result is null for query '{queryRtId}'.");
    }

    public static Exception GroupingOfDataFailed(INodeContext nodeContext, string detectorGroupByPath)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Grouping of data failed for path '{detectorGroupByPath}'. Please ensure the path is valid and the data can be grouped.");
    }

    public static Exception InputValueInvalidFormat(INodeContext nodeContext, string detectorPath, FormatException formatException)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Invalid format for value at path '{detectorPath}': {formatException.Message}", formatException);
    }

    public static Exception SpikeDetectionFailed(INodeContext nodeContext, Exception exception)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Spike detection failed: {exception.Message}", exception);
    }

    public static Exception ChangePointDetectionFailed(INodeContext nodeContext, Exception exception)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Change point detection failed: {exception.Message}", exception);
    }

    public static Exception DiscordApiFailed(INodeContext nodeContext, int statusCode, string responseBody,
        string channelId, string? retryAfter)
    {
        var retryPart = retryAfter == null ? "" : $" Retry-After={retryAfter}s.";
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Discord API returned HTTP {statusCode} for channel '{channelId}'.{retryPart} Response body: {responseBody}");
    }

    public static Exception DataSheetModelInvalid(INodeContext nodeContext, string path)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: The data-sheet model at path '{path}' is missing or is not a JSON object. " +
            "Please provide an object with 'title', optional 'subtitle', a 'sections' array and an optional footer.");
    }

    public static Exception PdfRenderFailed(INodeContext nodeContext, Exception exception)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Rendering the data-sheet PDF failed: {exception.Message}", exception);
    }

    public static Exception HtmlPdfRenderFailed(INodeContext nodeContext, Exception exception)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Rendering the HTML PDF failed: {exception.Message}", exception);
    }

    public static Exception PdfMergeInputEmpty(INodeContext nodeContext, string path)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: No PDFs to merge at path '{path}'. Please provide a non-empty array of base64 PDFs.");
    }

    public static Exception PdfMergeItemInvalid(INodeContext nodeContext, int index, Exception exception)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: PDF at index {index} could not be imported for merging: {exception.Message}. " +
            "Set FailOnInvalidPdf=false to skip unreadable PDFs instead.", exception);
    }

    public static Exception PdfMergeProducedNothing(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: None of the supplied PDFs could be imported, so no merged document was produced.");
    }

    public static Exception PdfTransformSourcesEmpty(INodeContext nodeContext, string path)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: No source PDFs at path '{path}'. Please provide a non-empty array of base64 PDFs.");
    }

    public static Exception PdfTransformOpsEmpty(INodeContext nodeContext, string path)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: No page operations at path '{path}'. Please provide a non-empty array of " +
            "{{ sourceIndex, pageIndex, rotate?, crop? }} objects.");
    }

    public static Exception PdfTransformSourceIndexOutOfRange(INodeContext nodeContext, int opIndex, int sourceIndex,
        int sourceCount)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Op {opIndex} references source index {sourceIndex}, but only {sourceCount} " +
            "source PDF(s) were supplied.");
    }

    public static Exception PdfTransformPageIndexOutOfRange(INodeContext nodeContext, int opIndex, int sourceIndex,
        int pageIndex, int pageCount)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Op {opIndex} references page {pageIndex} of source {sourceIndex}, which has " +
            $"{pageCount} page(s).");
    }

    public static Exception PdfTransformInvalidRotation(INodeContext nodeContext, int opIndex, int rotate)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Op {opIndex} has rotation {rotate}, which is not a multiple of 90 degrees.");
    }

    public static Exception PdfTransformSourceInvalid(INodeContext nodeContext, int sourceIndex, Exception? exception)
    {
        var detail = exception != null ? $": {exception.Message}" : ".";
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Source PDF at index {sourceIndex} could not be imported{detail} " +
            "Set FailOnInvalidPdf=false to skip unreadable sources instead.", exception ?? new InvalidOperationException("Unreadable source PDF."));
    }

    public static Exception PdfTransformProducedNothing(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: No pages could be assembled, so no output document was produced.");
    }

    public static Exception ZipEntriesInvalid(INodeContext nodeContext, string path)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: The ZIP entries at path '{path}' are missing or are not a JSON array of " +
            "{{ fileName, contentBase64 }} objects.");
    }

    public static Exception ZipEntryInvalid(INodeContext nodeContext, int index, string reason)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: ZIP entry at index {index} is invalid: {reason}.");
    }

    public static Exception ScratchSpaceRequired(INodeContext nodeContext, string reason)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: a per-execution scratch space is required ({reason}).");
    }

    /// <summary>
    /// A template names placeholders whose source this send path never supplied - a billing
    /// token on a path carrying no bill, or a customer token for an address that matched no
    /// customer. The resolver cannot tell such a token from one whose value happens to be empty,
    /// so it refuses rather than guessing which of the two a blank would mean.
    /// </summary>
    public static Exception PlaceholderSourceMissing(
        INodeContext nodeContext, IEnumerable<string> tokens, string sources)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: the template uses placeholder(s) {string.Join(", ", tokens)} " +
            $"whose source this send path does not provide ({sources}).");
    }

    /// <summary>
    /// An attachment names a binary the store does not hold. Distinct from a missing id: the id
    /// is there and points at nothing, which a restore without its blobs produces.
    /// </summary>
    public static Exception AttachmentBinaryNotFound(INodeContext nodeContext, string binaryId, Exception inner)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: attachment binary '{binaryId}' was not found in the binary store.",
            inner);
    }

    public static Exception InvalidHttpApiConfiguration(INodeContext nodeContext, string configurationName,
        Exception inner)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Global configuration '{configurationName}' cannot be read as HTTP API settings.",
            inner);
    }

    public static Exception IncompleteHttpApiConfiguration(INodeContext nodeContext, string configurationName)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Global configuration '{configurationName}' must provide both 'baseUrl' and 'apiKey'.");
    }

    public static Exception HttpPagingItemsPathUnusable(INodeContext nodeContext, string itemsPath,
        int page)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: The response for page {page} carries no array at '{itemsPath}'. " +
            "An empty array ends the walk; a missing or non-array value means the response shape changed.");
    }

    public static Exception HttpPagingCapReached(INodeContext nodeContext, int maxPages)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: The paged request reached its limit of {maxPages} pages. " +
            "Raise maxPages if the collection really is that large, or check that the target honours " +
            "the page parameter - the result would otherwise be truncated silently.");
    }

    public static Exception HttpPagingConflictsWithOption(INodeContext nodeContext, string option)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: {option} describes a single response and cannot be combined " +
            "with paging, which writes the collected elements of every page.");
    }

    public static Exception HttpPagingParameterAlreadyInQuery(INodeContext nodeContext,
        string parameterName)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: The URL already carries a '{parameterName}' query parameter, " +
            "which the page walk also appends. Remove it from the URL, or name the paging parameter " +
            "differently.");
    }

    public static Exception HttpPagingItemsPathNotSet(INodeContext nodeContext)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Paging needs an itemsPath naming the array inside one response.");
    }

    public static Exception HttpRequestFailed(INodeContext nodeContext, string url, int? statusCode,
        int attempts, string detail, string? responseBody = null)
    {
        var status = statusCode is null ? "no response" : $"HTTP {statusCode}";
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Request to '{url}' failed after {attempts} attempts ({status}): {detail}")
        {
            ResponseBody = responseBody
        };
    }

    public static Exception InvalidHttpNodeOption(INodeContext nodeContext, string detail)
    {
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: {detail}");
    }

    public static Exception UnusableAuthHeaderName(INodeContext nodeContext, string headerName)
    {
        // The value is deliberately absent from the message: it is the API key.
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: authHeaderName '{headerName}' is not a usable HTTP header name. " +
            "A header name is a token: letters, digits and !#$%&'*+-.^_`|~, with no spaces.");
    }

    public static Exception HttpPagingUrlHasFragment(INodeContext nodeContext, string url)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: URL '{url}' carries a fragment while paging is configured. " +
            "A fragment is never sent to the server, so the page parameters appended after it would " +
            "never reach the target and the walk would run to its limit against the first page. " +
            "Remove the fragment from the URL.");
    }

    public static Exception InvalidHttpRetryOptions(INodeContext nodeContext, string detail)
    {
        return new MeshAdapterPipelineExecutionException($"[{nodeContext.NodePath}]: {detail}");
    }

    public static Exception HttpApiBaseUrlNotAbsolute(INodeContext nodeContext, string configurationName,
        string baseUrl)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Global configuration '{configurationName}' has baseUrl '{baseUrl}', " +
            "which is not an absolute http or https URL.");
    }

    public static Exception AuthHeaderCollision(INodeContext nodeContext, string headerName)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Header '{headerName}' is both the auth header of the configured " +
            "API and a header parameter, so the request would carry two values for it. Rename one of " +
            "them, or drop the ApiConfiguration and supply the header yourself.");
    }

    public static Exception AuthHeaderNotAccepted(INodeContext nodeContext, string headerName)
    {
        // The value is deliberately absent from the message: it is the API key.
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: Header name '{headerName}' is not a valid HTTP header name.");
    }

    public static Exception SchemeQualifiedUrlWithHttpApiConfiguration(INodeContext nodeContext, string url)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeContext.NodePath}]: URL '{url}' names its own scheme while an ApiConfiguration is " +
            "set, which configures the host to talk to. Configure a path relative to the configured " +
            "base URL, or drop the ApiConfiguration and supply the header yourself.");
    }

    /// <summary>
    ///     AB#9776: the pipeline's service account configuration names a tenant other than the pipeline's own. Its
    ///     roles would be applied to the pipeline's repository, so the execution is refused instead of continued as
    ///     the system context.
    /// </summary>
    public static Exception ServiceAccountTenantMismatch(string tenantId, string clientId, string configuredTenantId)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{tenantId}]: The pipeline runs under service account client '{clientId}', whose configuration names " +
            $"the tenant '{configuredTenantId}'. A service account acts only in the pipeline's own tenant, so the " +
            "execution is refused. Leave TenantId of the ServiceAccountConfiguration empty or set it to the " +
            "pipeline's tenant.");
    }

    /// <summary>
    ///     The pipeline has a service account but its identity could not be established (AB#5028).
    ///     Deliberately fatal: falling back to the system context would run the pipeline with MORE
    ///     rights than the operator granted, and nothing downstream could tell that apart from a
    ///     correctly restricted run.
    /// </summary>
    public static Exception ServiceAccountIdentityUnavailable(string tenantId, string clientId)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{tenantId}]: The pipeline runs under service account client '{clientId}', but no token " +
            "could be acquired for it, so its identity is unknown. The execution is refused rather " +
            "than continued as the system context, which would bypass data permissions. Check the " +
            "ServiceAccountConfiguration (issuer, client id, client secret) and the identity service.");
    }

    /// <summary>
    ///     Why a mail trigger has no mode that leaves the message where it is (AB#5372). Carried in
    ///     the message rather than only in a comment, because the person who has to repair the
    ///     configuration reads the log, not the source.
    /// </summary>
    private const string MailboxIsTheBookkeeping =
        "Nothing in OctoMesh records which mail was already processed — the mailbox IS the " +
        "bookkeeping. The three valid modes work precisely because each one takes the message out " +
        "of the search the next poll runs: MoveToFolders (moved out of the source folder), Delete " +
        "(removed) or MarkAsRead (flagged \\Seen, which the IMAP channel's NotSeen search then " +
        "skips). A mode that leaves the message in the search result re-fetches the same capped " +
        "batch (maxMessagesPerPoll) for ever and never reaches the mail behind the cap, so the " +
        "import runs for ever, reports success and imports nothing new — the shape of AB#5336 " +
        "(1697 mails, three pod restarts, no progress).";

    /// <summary>
    ///     A mail trigger starts with no post-processing mode configured and none derivable
    ///     (AB#5372). Raised at trigger START, so a configuration that cannot work is heard when
    ///     the pipeline is deployed instead of running for ever and importing nothing.
    /// </summary>
    /// <param name="nodeType">The node as a pipeline definition names it, e.g. <c>FromEmail@1</c>.</param>
    /// <param name="howToFix">
    ///     The channel's own repair instruction — which properties an operator sets to get a mode.
    /// </param>
    public static Exception MailPostProcessingModeNotConfigured(string nodeType, string howToFix)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeType}]: no post-processing mode is configured and none can be derived, so this " +
            "trigger would poll a mailbox it never changes. " + MailboxIsTheBookkeeping +
            $" Set postProcessingMode to MoveToFolders, Delete or MarkAsRead. {howToFix}");
    }

    /// <summary>
    ///     Post-processing <c>MarkAsRead</c> while the poll searches ALL mails (5.10.2026): the
    ///     \Seen flag only takes a mail out of a <c>NotSeen</c> search, so this pair re-imports the
    ///     same capped batch for ever. Raised at trigger start, so the deploy says so.
    /// </summary>
    public static Exception MailMarkAsReadNeedsOnlyUnread(string nodeType)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeType}]: post-processing mode MarkAsRead needs onlyUnread = true — the read flag " +
            "only takes a mail out of the next poll when the poll searches unread mails. " +
            MailboxIsTheBookkeeping +
            " Switch onlyUnread on (the settings' EmailImportOnlyUnread), or use MoveToFolders or Delete.");
    }

    /// <summary>
    ///     A settings entity still stores the post-processing mode <c>None</c>, which AB#5372
    ///     removed. Deliberately louder than the reader's usual "an unknown name means not
    ///     configured": that fallback would silently replace an operator's stored decision with a
    ///     derived one, and a stored <c>None</c> is the one value whose derived replacement changes
    ///     what happens to somebody's mailbox.
    /// </summary>
    public static Exception MailPostProcessingModeRemoved(string nodeType, string attributeName,
        string storedValue, string suggestion)
    {
        return new MeshAdapterPipelineExecutionException(
            $"[{nodeType}]: the settings attribute '{attributeName}' stores the post-processing mode " +
            $"'{storedValue}', which no longer exists — it was REMOVED (AB#5372) because it never " +
            "worked. " + MailboxIsTheBookkeeping +
            $" Store MoveToFolders, Delete or MarkAsRead instead; {suggestion}");
    }

    /// <summary>
    ///     AB#5370: listing a mailbox's folders failed. <paramref name="reason" /> is already worded
    ///     for the operator who configured the connection (see <c>MailFolderListingException</c>) and
    ///     is passed through WITHOUT the usual node-path prefix: the HTTP route hands this message
    ///     straight to the settings page, where "[ListMailFolders]:" is noise to the person who has to
    ///     fix a password or a permission. The channel names the card it belongs to.
    /// </summary>
    public static Exception MailFolderListingFailed(string channel, string reason, Exception inner)
    {
        var channelLabel = channel == "Graph" ? "Microsoft 365" : "IMAP";
        return new MeshAdapterPipelineExecutionException($"{channelLabel}: {reason}", inner);
    }

    /// <summary>
    ///     AB#5370: the channel to list is neither <c>Imap</c> nor <c>Graph</c>. Prefix-less like
    ///     <see cref="MailFolderListingFailed" /> — it lands on the same settings card.
    /// </summary>
    public static Exception MailFolderChannelInvalid(string? value)
    {
        return new MeshAdapterPipelineExecutionException(
            "The mail channel must be 'Imap' or 'Graph', got " +
            (string.IsNullOrWhiteSpace(value) ? "nothing" : $"'{value}'") +
            " — set channel on the node, or channelPath to where the request carries it.");
    }

    /// <summary>
    ///     The import channel to test is none of <c>Imap</c>, <c>Graph</c>, <c>Teams</c>, <c>Signal</c>.
    ///     Prefix-less like <see cref="MailFolderChannelInvalid" /> — it lands on the settings page.
    /// </summary>
    public static Exception ImportConnectionChannelInvalid(string? value)
    {
        return new MeshAdapterPipelineExecutionException(
            "The import channel must be 'Imap', 'Graph', 'Teams' or 'Signal', got " +
            (string.IsNullOrWhiteSpace(value) ? "nothing" : $"'{value}'") +
            " — set channel on the node, or channelPath to where the request carries it.");
    }
}
