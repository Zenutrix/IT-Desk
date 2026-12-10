namespace ITDesk.Core.Tests;

/// <summary>Quantensichere Szenarien gegen PostgreSQL (<c>ITDESK_TEST_PG=1</c>) und SQL Server (<c>ITDESK_TEST_MSSQL=1</c>).</summary>
public class PostQuantumServerTests
{
    private static ITestServer Pg() => new PgTestServer();
    private static ITestServer Sql() => new SqlTestServer();

    [PgFact] public Task Pg_New_Database_Is_PostQuantum_From_Start() => PostQuantumScenarios.New_Database_Is_PostQuantum_From_Start(Pg);
    [PgFact] public Task Pg_Old_Accounts_Migrate() => PostQuantumScenarios.Old_Accounts_Migrate_And_Key_Is_Rotated_Once_All_Are_Hybrid(Pg);
    [PgFact] public Task Pg_Foreign_Kem_Key_Is_Not_Accepted() => PostQuantumScenarios.Stripped_PQ_Proof_Or_Foreign_Kem_Key_Is_Not_Accepted(Pg);

    [SqlFact] public Task Sql_New_Database_Is_PostQuantum_From_Start() => PostQuantumScenarios.New_Database_Is_PostQuantum_From_Start(Sql);
    [SqlFact] public Task Sql_Old_Accounts_Migrate() => PostQuantumScenarios.Old_Accounts_Migrate_And_Key_Is_Rotated_Once_All_Are_Hybrid(Sql);
    [SqlFact] public Task Sql_Foreign_Kem_Key_Is_Not_Accepted() => PostQuantumScenarios.Stripped_PQ_Proof_Or_Foreign_Kem_Key_Is_Not_Accepted(Sql);
}
