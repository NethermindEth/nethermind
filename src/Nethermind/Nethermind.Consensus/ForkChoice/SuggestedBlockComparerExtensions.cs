// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Core;

namespace Nethermind.Consensus.ForkChoice;

public static class SuggestedBlockComparerExtensions
{
    /// <summary>
    /// Suggests <paramref name="block"/> to <paramref name="blockTree"/>, processed with
    /// <see cref="BlockTreeSuggestOptions.ShouldProcess"/> only when <paramref name="suggestedBlockComparer"/> finds it improves on
    /// the best suggested block.
    /// </summary>
    /// <remarks>For suggesters that may receive competing blocks, such as peers' blocks.</remarks>
    public static AddBlockResult SuggestBlock(this ISuggestedBlockComparer suggestedBlockComparer, IBlockTree blockTree, Block block, BlockTreeSuggestOptions options)
    {
        if (IsForced(block, options)) return blockTree.SuggestBlock(block, options);

        bool improves = suggestedBlockComparer.ImprovesBestSuggestedBody(block.Header);
        AddBlockResult result = blockTree.SuggestBlock(block, improves ? options : WithoutProcessing(options));
        if (result == AddBlockResult.Added) suggestedBlockComparer.UpdateBestSuggestedHeader(blockTree, block, improves, options);
        return result;
    }

    /// <inheritdoc cref="SuggestBlock"/>
    public static async ValueTask<AddBlockResult> SuggestBlockAsync(this ISuggestedBlockComparer suggestedBlockComparer, IBlockTree blockTree, Block block, BlockTreeSuggestOptions options)
    {
        if (IsForced(block, options)) return await blockTree.SuggestBlockAsync(block, options);

        bool improves = suggestedBlockComparer.ImprovesBestSuggestedBody(block.Header);
        AddBlockResult result = await blockTree.SuggestBlockAsync(block, improves ? options : WithoutProcessing(options));
        if (result == AddBlockResult.Added) suggestedBlockComparer.UpdateBestSuggestedHeader(blockTree, block, improves, options);
        return result;
    }

    /// <summary>Genesis and beacon-filled blocks are processed whatever the comparer says.</summary>
    private static bool IsForced(Block block, BlockTreeSuggestOptions options) =>
        block.IsGenesis || options.ContainsFlag(BlockTreeSuggestOptions.FillBeaconBlock);

    /// <summary>Stores the block without processing it, and without setting it as main when processing would not have.</summary>
    private static BlockTreeSuggestOptions WithoutProcessing(BlockTreeSuggestOptions options) =>
        !options.ContainsFlag(BlockTreeSuggestOptions.ShouldProcess) ? options
        : options.ContainsFlag(BlockTreeSuggestOptions.ForceSetAsMain) ? options & ~BlockTreeSuggestOptions.ShouldProcess
        : (options & ~BlockTreeSuggestOptions.ShouldProcess) | BlockTreeSuggestOptions.ForceDontSetAsMain;

    /// <summary>Moves <see cref="IBlockTree.BestSuggestedHeader"/> to an improving block the tree did not process, which it does not move itself.</summary>
    private static void UpdateBestSuggestedHeader(this ISuggestedBlockComparer suggestedBlockComparer, IBlockTree blockTree, Block block, bool improves, BlockTreeSuggestOptions options)
    {
        if (improves && !options.ContainsFlag(BlockTreeSuggestOptions.ShouldProcess) && !suggestedBlockComparer.IsLighterThanBestSuggestedHeader(block.Header))
        {
            blockTree.UpdateBestSuggested(block, updateHeader: true, process: false, nonBlockingProcessing: false);
        }
    }
}
