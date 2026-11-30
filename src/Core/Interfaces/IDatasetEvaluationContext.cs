using System;
using System.Collections.Generic;
using System.Data;
using System.Text;

namespace SqlBuildingBlocks.Interfaces
{
    public interface IDatasetEvaluationContext
    {
        public DataRow? CurrentSourceRow { get; }
    }
}
