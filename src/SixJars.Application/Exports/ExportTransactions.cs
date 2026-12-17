using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using SixJars.Application.Books;
using SixJars.Application.Common;
using SixJars.Domain.Books;
using SixJars.Domain.Common;
using SixJars.Domain.Transactions;

namespace SixJars.Application.Exports;

/// <summary>
/// 交易明細匯出（spec §8.3、CONTEXT.md「匯出」）：CSV 或 xlsx，<b>只含未刪除的交易</b>，不可還原（還原用備份）。
/// 依日期、再依建立順序排列，與交易清單相同。
/// </summary>
/// <param name="FromMonth">歸屬月份下限（yyyymm，含），不是交易日期的月份；省略表示不限。</param>
/// <param name="ToMonth">歸屬月份上限（yyyymm，含）；省略表示不限。</param>
public sealed record ExportTransactions(Guid BookId, int? FromMonth, int? ToMonth, TransactionExportFormat Format)
    : IRequest<ExportedFile>, IBookScoped;

/// <summary>下載的檔案內容、MIME 類型與檔名。</summary>
public sealed record ExportedFile(byte[] Content, string ContentType, string FileName);

internal sealed class ExportTransactionsValidator : AbstractValidator<ExportTransactions>
{
    public ExportTransactionsValidator()
    {
        RuleFor(q => q.FromMonth).MustBeBudgetMonthKey("起始月份");
        RuleFor(q => q.ToMonth).MustBeBudgetMonthKey("結束月份");
        RuleFor(q => q.FromMonth)
            .Must((q, from) => from <= q.ToMonth)
            .When(q => q.FromMonth is not null && q.ToMonth is not null)
            .WithMessage("起始月份不可晚於結束月份。");
    }
}

internal sealed class ExportTransactionsHandler(ISixJarsDbContext db, IEnumerable<ITransactionSheetWriter> writers, TimeProvider clock, IBookReader books)
    : IRequestHandler<ExportTransactions, ExportedFile>
{
    public async Task<ExportedFile> Handle(ExportTransactions request, CancellationToken cancellationToken)
    {
        var writer = writers.Single(w => w.Format == request.Format);
        var book = await books.GetReadOnlyBookAsync(request.BookId, cancellationToken);
        var bookId = new BookId(request.BookId);

        // 一般查詢：query filter 排除已軟刪除的交易（備份才用 IgnoreQueryFilters）。
        var query = db.Transactions.AsNoTracking().Where(t => t.BookId == bookId);
        if (request.FromMonth is { } fromKey)
        {
            var from = BudgetMonth.FromKey(fromKey);
            query = query.Where(t => t.BudgetMonth >= from);
        }

        if (request.ToMonth is { } toKey)
        {
            var to = BudgetMonth.FromKey(toKey);
            query = query.Where(t => t.BudgetMonth <= to);
        }

        var transactions = await query.OrderBy(t => t.Date).ThenBy(t => t.Id).ToListAsync(cancellationToken);
        var rows = transactions.Select(t => ToRow(book, t)).ToList();
        return new ExportedFile(writer.Write(rows), writer.ContentType, $"sixjars-transactions-{FileNameSuffix(request)}.{writer.Extension}");
    }

    /// <summary>有選範圍時以範圍命名，同一天匯出不同月份才分得出來；沒選時用匯出時間在台北的日期。</summary>
    private string FileNameSuffix(ExportTransactions request) => (request.FromMonth, request.ToMonth) switch
    {
        (null, null) => $"{TaipeiTime.DateOf(clock.GetUtcNow()):yyyyMMdd}",
        ({ } from, null) => $"from-{from}",
        (null, { } to) => $"to-{to}",
        ({ } from, { } to) when from == to => $"{from}",
        ({ } from, { } to) => $"{from}-{to}",
    };

    private static TransactionExportRow ToRow(Book book, Transaction t)
    {
        var category = t.CategoryId is { } categoryId ? book.GetCategory(categoryId) : null;
        var parent = category?.ParentId is { } parentId ? book.GetCategory(parentId) : null;
        var tags = t.TagIds.Select(book.GetTag).OrderBy(tag => tag.SortOrder).Select(tag => tag.Name).ToList();
        return new TransactionExportRow(
            t.Date,
            t.BudgetMonth.Key,
            TransactionKindNames.Of(t.Kind),
            book.GetAccount(t.AccountId).Name,
            t.CounterAccountId is { } counter ? book.GetAccount(counter).Name : null,
            parent?.Name ?? category?.Name,
            parent is null ? null : category!.Name,
            t.PlanningFundId is { } fund ? book.GetPlanningFund(fund).Name : null,
            t.Amount,
            t.LoanPrincipal,
            t.LoanInterest,
            tags.Count == 0 ? null : string.Join("、", tags),
            t.Note);
    }
}
