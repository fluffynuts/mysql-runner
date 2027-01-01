using NUnit.Framework;
using PeanutButter.Utils;
using System;
using System.Collections.Generic;
using MySqlConnector;

namespace mysql_runner.tests;

[TestFixture]
public class TestStatementReader
{
    [Test]
    public void ShouldRetrieveSingleUnterminatedStatement()
    {
        // Arrange
        using var file = new AutoTempFile("select * from foo");
        using var sut = Create(file.Path);
        // Act
        var result = sut.ReadAllStatements();
        // Assert
        Expect(result)
            .To.Equal(new[] { "select * from foo" });
    }

    [Test]
    public void ShouldRetrieveASingleTerminatedStatement()
    {
        // Arrange
        using var file = new AutoTempFile("select * from foo;");
        using var sut = Create(file.Path);

        // Act
        var result = sut.ReadAllStatements();
        // Assert
        Expect(result)
            .To.Equal(new[] { "select * from foo;" });
    }

    [Test]
    public void ShouldRetrieveTwoTerminatedStatements()
    {
        // Arrange
        using var file = new AutoTempFile(@"
select * from foo;
select * from bar;
");
        using var sut = Create(file.Path);
        // Act
        var result = sut.ReadAllStatements();
        // Assert
        Expect(result)
            .To.Equal(new[]
            {
                "select * from foo;",
                "select * from bar;"
            });
    }

    [Test]
    public void ShouldRetrieveTwoTerminatedStatementsWithTerminatorInStrangePlace()
    {
        // Arrange
        using var file = new AutoTempFile(@"
select * from foo
;
select * from bar;
");
        using var sut = Create(file.Path);
        // Act
        var result = sut.ReadAllStatements();
        // Assert
        Expect(result)
            .To.Equal(new[]
            {
                $"select * from foo{Environment.NewLine};",
                "select * from bar;"
            });
    }

    [Test]
    public void ShouldNotSplitOutCodeInBeginEndBlock()
    {
        // Arrange
        var someTrigger = @"
AFTER UPDATE ON some_table
FOR EACH ROW
BEGIN
    IF NEW.`flag` <> OLD.`flag`
    THEN
        insert into `logs` (`message`) values ('flag changed');
    END IF
END
";
        using var file = new AutoTempFile(someTrigger);
        using var sut = Create(file.Path);

        // Act
        var result = sut.ReadAllStatements();
        // Assert
        Expect(result)
            .To.Contain.Only(1).Item(
                () => string.Join("\n", result)
            );
        var sanitizedResult = string.Join(" ", result)
            .RegexReplace("\\s+", " ")
            .Trim();
        var sanitizedTrigger = someTrigger.RegexReplace(
            "\\s+", " "
        ).Trim();
        Expect(sanitizedResult)
            .To.Equal(sanitizedTrigger);
    }

    [Test]
    public void ShouldCountBeginEndBlockOnlyOnce()
    {
        // Arrange
        var statementA = "insert into `logs` (`message`) values ('should be included');";
        var statementB = "insert into `logs` (`message`) values ('should not be included');";

        var someTrigger = $@"
AFTER UPDATE ON some_table
FOR EACH ROW
BEGIN
--This comment causes double counting
    {statementA}
END
BEGIN
--This statement block should not be in the list
    {statementB}
END
";
        using var file = new AutoTempFile(someTrigger);
        using var sut = Create(file.Path);

        // Act
        var result = sut.Next();

        // Assert
        Expect(result).To.Contain(statementA);
        Expect(result).To.Not.Contain(statementB);
    }

    [Test]
    public void ShouldKeepStatementWithCustomDelimiterInOnePiece()
    {
        // Arrange
        var trigger = @"create trigger log_flag after update on some_table
for each row
begin
    if NEW.`flag` <> OLD.`flag`
    then
        insert into `logs` (`message`) values ('flag changed');
    end if;
end";
        using var file = new AutoTempFile($@"
select * from foo;
DELIMITER ;;
{trigger};;
DELIMITER ;
select * from bar;
");
        using var sut = Create(file.Path);

        // Act
        var result = sut.ReadAllStatements();

        // Assert
        Expect(result)
            .To.Equal(new[]
            {
                "select * from foo;",
                trigger,
                "select * from bar;"
            });
    }

    [Test]
    public void ShouldSplitStatementsOnCustomDelimiter()
    {
        // Arrange
        var procedureA = @"create procedure a()
begin
    select 1;
    select 2;
end";
        var procedureB = @"create procedure b()
begin
    select 3;
end";
        using var file = new AutoTempFile($@"
delimiter $$
{procedureA} $$
{procedureB}
$$
delimiter ;
call a();
");
        using var sut = Create(file.Path);

        // Act
        var result = sut.ReadAllStatements();

        // Assert
        Expect(result)
            .To.Equal(new[]
            {
                procedureA,
                procedureB,
                "call a();"
            });
    }

    [Test]
    public void ShouldReadTriggerFromMySqlDump()
    {
        // Arrange
        var trigger = @"/*!50003 CREATE*/ /*!50017 DEFINER=`root`@`localhost`*/ /*!50003 TRIGGER `log_flag` AFTER UPDATE ON `some_table` FOR EACH ROW BEGIN
    insert into `logs` (`message`) values ('flag changed');
END */";
        using var file = new AutoTempFile($@"
/*!50003 SET sql_mode = '' */ ;
DELIMITER ;;
{trigger};;
DELIMITER ;
/*!50003 SET sql_mode = @saved_sql_mode */ ;
");
        using var sut = Create(file.Path, new[] { "--include-mysql-comments" });

        // Act
        var result = sut.ReadAllStatements();

        // Assert
        Expect(result)
            .To.Equal(new[]
            {
                "/*!50003 SET sql_mode = '' */ ;",
                trigger,
                "/*!50003 SET sql_mode = @saved_sql_mode */ ;"
            });
    }

    [Test]
    [Explicit("looks like one can't have DELIMITER statements in commands - there is an open bug about this that was 'resolved', but perhaps not")]
    public void DelimitersInMySqlCommands()
    {
        // Arrange
        var sql = @"
DELIMITER ;;
select * from customers limit 10;;
DELIMITER ;
";
        // Act
        using var conn = new MySqlConnection(
            "SERVER=localhost; DATABASE=yumbi; UID=yumbidev; PASSWORD=yumbidev; POOLING=true;Allow User Variables=true; Connection Lifetime=600; Max Pool Size=50;"
        );
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            Console.WriteLine(reader["id"]);
        }
        // Assert
    }

    [Test]
    public void ShouldExcludeMySqlSpecificComments()
    {
        // Arrange
        var someTrigger = $@"/*!50001 Create*/";

        using var file = new AutoTempFile(someTrigger);
        using var sut = Create(file.Path);

        // Act
        var result = sut.Next();

        // Assert
        Expect(result).To.Be.Null();
    }

    [Test]
    public void ShouldIncludeMySqlSpecificComments()
    {
        // Arrange
        var someTrigger = $@"/*!50001 Create*/";

        using var file = new AutoTempFile(someTrigger);
        using var sut = Create(file.Path, new string[] { "--include-mysql-comments" });

        // Act
        var result = sut.Next();

        // Assert
        Expect(result).To.Equal(someTrigger);
    }

    [Test]
    public void ShouldExcludeMultilineComments()
    {
        // Arrange
        var someTrigger = $@"/*!50001 MySqlSpecific Comment
AFTER UPDATE ON some_table
FOR EACH ROW
BEGIN
    IF NEW.`flag` <> OLD.`flag`
    THEN
        insert into `logs` (`message`) values ('flag changed');
    END IF
END*/
";
        using var file = new AutoTempFile(someTrigger);
        using var sut = Create(file.Path);

        // Act
        var result = sut.Next();

        // Assert
        Expect(result).To.Be.Null();
    }

    private StatementReader Create(string filePath, string[] args = null)
    {
        if (args == null)
            args = new string[0];

        return new StatementReader(filePath, new Options(args));
    }
}

public static class StatementReaderExtensions
{
    public static string[] ReadAllStatements(
        this StatementReader reader)
    {
        var result = new List<string>();
        var current = reader.Next();
        while (!(current is null))
        {
            result.Add(current);
            current = reader.Next();
        }

        return result.ToArray();
    }
}